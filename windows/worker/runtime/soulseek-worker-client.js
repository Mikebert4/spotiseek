const { EventEmitter } = require("node:events");
const { Worker } = require("node:worker_threads");
const path = require("node:path");
const fs = require("node:fs");
const { cancelledError, throwIfCancelled, abortable } = require("./cancellation");

class SoulseekWorkerClient extends EventEmitter {
  constructor(username, password, options = {}) {
    super();
    this.options = { workerFile: path.join(__dirname, "soulseek-worker.js"), heartbeatTimeoutMs: 15000, restartDelayMs: 1000, readyTimeoutMs: 30000, requestTimeoutMs: 300000,
      searchRequestTimeoutMs: options.requestTimeoutMs || 150000, verifyRequestTimeoutMs: options.requestTimeoutMs || 30000,
      maxRestarts: 5, maxConcurrent: 20, cancelTimeoutMs: 1000, searchQueueHeartbeatMs: 10000, ...options };
    this.workerData = { username, password, ...options.workerData };
    this.setMaxListeners(Math.max(32, this.options.maxConcurrent + 4));
    this.closed = false;
    this.worker = null;
    this.state = "starting";
    this.restarts = 0;
    this.restartTimes = [];
    this.pending = new Map();
    this.cancellations = new WeakMap();
    this.cancelling = new Map();
    this.slots = 0;
    this.waiters = [];
    this.requestId = 0;
    this.stats = {};
    this.restartTimer = null;
    this.start();
    this.watchdog = setInterval(() => {
      if (this.worker && Date.now() - this.lastHeartbeat > this.options.heartbeatTimeoutMs) this.fail(this.worker, "Soulseek stopped responding; restarting its worker.");
    }, Math.max(50, Math.min(1000, this.options.heartbeatTimeoutMs / 3)));
  }

  notify(state, message) {
    this.state = state;
    if (message) this.emit("log", { level: state === "failed" ? "error" : state === "restarting" ? "warn" : "info", message });
    this.emit("state", this.getStatus());
  }

  start() {
    if (this.closed) return;
    this.lastHeartbeat = Date.now();
    this.notify("connecting", "Connecting to Soulseek in its separate worker.");
    const worker = new Worker(this.options.workerFile, { workerData: { ...this.workerData, reconnectDelayMs: Math.min(300000, 30000 * 2 ** (this.connectionFailures || 0)) }, stdout: true, stderr: true, resourceLimits: { maxOldGenerationSizeMb: 256 } });
    this.worker = worker;
    const forward = (stream, level) => {
      let partial = "";
      stream.on("data", chunk => {
        partial += chunk.toString();
        const lines = partial.split(/\r?\n/);
        partial = lines.pop();
        for (const message of lines) if (message.trim()) this.emit("log", { level, message: message.slice(0, 2000) });
        if (partial.length > 8000) { this.emit("log", { level, message: partial.slice(0, 2000) }); partial = ""; }
      });
    };
    forward(worker.stdout, "info");
    forward(worker.stderr, "error");
    worker.on("message", message => {
      if (this.worker !== worker || this.closed) return;
      if (message.type === 'network-pause') {
        if (message.kind === 'connection') this.connectionFailures = (this.connectionFailures || 0) + 1;
        this.networkPause = { until: message.until, reason: message.reason, kind: message.kind };
        this.notify('paused', `${message.reason} New searches are waiting; reconnecting will not be attempted before ${new Date(message.until).toISOString()}.`);
        if (message.reconnect) {
          clearTimeout(this.networkTimer);
          this.networkTimer = setTimeout(() => this.fail(worker, 'The Soulseek waiting period ended; reconnecting once.'), Math.max(1, message.until - Date.now()));
        }
      }
      if (message.type === "heartbeat") {
        this.lastHeartbeat = Date.now();
        this.stats = message.stats || {};
        this.lastWorkerReady = message.ready;
        if (message.ready && this.state !== "ready" && !(this.networkPause && this.networkPause.until > Date.now())) { this.networkPause = null; this.connectionFailures = 0; this.notify("ready", "Soulseek is connected."); }
        else if (!message.ready && this.state === "ready") this.fail(worker, "The Soulseek connection was lost; reconnecting its worker.");
      }
      if (message.type === "ready" && this.state !== "ready" && !(this.networkPause && this.networkPause.until > Date.now())) { this.lastWorkerReady = true; this.networkPause = null; this.connectionFailures = 0; this.notify("ready", "Soulseek is connected."); }
      if (message.type === 'decision-request' || message.type === 'decision-cancel') {
        const request = this.pending.get(message.id);
        if (!request || request.type !== 'download' || !this.workerData.nativeSearchDecisions) return;
        if (message.type === 'decision-request') {
          this.retireDecision(request);
          request.decision = { id: message.decisionId, transferId: message.id, ...message.request };
          request.decisionLifetime = new AbortController();
        } else if (request.decision?.id === message.decisionId) this.retireDecision(request);
      }
      if (message.type === "temporary") {
        const request = this.pending.get(message.id) || (this.cancelling.get(message.id) || {}).request;
        if (request && request.directory && typeof message.path === "string" &&
            path.resolve(path.dirname(message.path)) === path.resolve(request.directory) &&
            /^\..+\.[0-9a-f-]{36}\.partial$/i.test(path.basename(message.path))) {
          this.forgetTemporary(request.temporary);
          try { this.options.transferJournal?.record(message.path); }
          catch (_) {
            this.emit("log", { level: "error", message: "The transfer could not be registered for crash recovery." });
            // The worker cannot create the partial without an acknowledgement.
            return;
          }
          request.temporary = message.path;
          worker.postMessage({ type: "temporary-ack", id: message.id });
        }
      }
      if (message.type === "progress") {
        const request = this.pending.get(message.id);
        if (request && !(request.signal && request.signal.aborted)) {
          if (['searching', 'downloading', 'verifying'].includes(message.progress.state) && message.progress.state !== request.phase) {
            this.armRequest(message.id, request, message.progress.state);
          }
          this.searchWaiting(message.id, request, message.progress);
          if (request.onProgress) request.onProgress(message.progress);
        }
      }
      if (message.type === "result") {
        if (this.cancelling.has(message.id)) { this.finishCancellation(message.id); return; }
        const request = this.pending.get(message.id);
        if (request) {
          this.pending.delete(message.id);
          this.retireDecision(request);
          clearTimeout(request.timer);
          this.forgetTemporary(request.temporary);
          if (message.error) { const error = new Error(message.error); error.code = message.errorCode; request.reject(error); }
          else request.resolve(message.result);
        }
      }
      if (message.type === "cancelled") this.finishCancellation(message.id);
    });
    worker.on("error", error => this.fail(worker, `Soulseek worker failed: ${error.message}`));
    worker.on("exit", code => { if (!this.closed && this.worker === worker) this.fail(worker, `Soulseek worker exited (${code}).`); });
  }

  fail(worker, message) {
    if (this.closed || this.worker !== worker) return;
    this.worker = null;
    this.lastWorkerReady = false; clearTimeout(this.networkTimer);
    const error = new Error(message);
    const temporary = [...this.pending.values()].filter(request => request.temporary).map(request => request.temporary);
    error.code = "WORKER_RESTART";
    for (const request of this.pending.values()) { this.retireDecision(request); clearTimeout(request.timer); request.reject(error); }
    this.pending.clear();
    this.restartTimes = this.restartTimes.filter(time => Date.now() - time < 60000);
    const restartAllowed = this.restartTimes.length < this.options.maxRestarts;
    this.notify(restartAllowed ? "restarting" : "failed", restartAllowed ? message : `${message} Repeated failures stopped automatic recovery; restart SpotifySeek after checking the log.`);
    if (restartAllowed) { this.restarts++; this.restartTimes.push(Date.now()); }
    worker.terminate().catch(() => {}).finally(async () => {
      for (const filename of temporary) await this.removeTemporary(filename);
      for (const [id, item] of this.cancelling) if (item.worker === worker) await this.finishCancellation(id);
      if (restartAllowed && !this.closed) this.restartTimer = setTimeout(() => this.start(), Math.max(this.options.restartDelayMs, (this.networkPause && this.networkPause.until || 0) - Date.now()));
    });
  }

  waitReady(signal, onConnectionWait) {
    if (signal && signal.aborted) return Promise.reject(cancelledError());
    if (this.closed || this.state === "failed") return Promise.reject(new Error("Soulseek is stopped. Restart SpotifySeek to reconnect."));
    if (this.worker && (this.state === "ready" || this.state === 'paused' && this.lastWorkerReady)) return Promise.resolve();
    return new Promise((resolve, reject) => {
      let timer;
      const arm = () => {
        const now = Date.now();
        const until = this.networkPause?.until > now ? this.networkPause.until : now + this.options.readyTimeoutMs;
        onConnectionWait?.({
          searchWaitReason: this.networkPause?.kind === 'restriction' ? 'restriction' : 'connection',
          searchWaitUntil: until,
          searchQueuePosition: 1
        });
        clearTimeout(timer);
        timer = setTimeout(() => {
          cleanup();
          reject(new Error("Soulseek has not connected yet. Check its login messages and try again."));
        }, this.options.readyTimeoutMs + Math.max(0, (this.networkPause?.until || 0) - now));
      };
      const cleanup = () => { clearTimeout(timer); this.off("state", changed); if (signal) signal.removeEventListener("abort", aborted); };
      const aborted = () => { cleanup(); reject(cancelledError()); };
      const changed = () => {
        if (this.worker && (this.state === "ready" || this.state === 'paused' && this.lastWorkerReady)) { cleanup(); resolve(); }
        else if (this.closed || this.state === "failed") { cleanup(); reject(new Error("Soulseek is stopped. Restart SpotifySeek to reconnect.")); }
        else if (this.state === 'paused') arm();
      };
      arm();
      this.on("state", changed);
      if (signal) signal.addEventListener("abort", aborted, { once: true });
    });
  }

  download(...args) {
    return this.downloadWithSignal(null, ...args);
  }

  armRequest(id, request, phase, remaining) {
    clearTimeout(request.timer);
    request.phase = phase;
    const duration = remaining === undefined ? phase === 'searching' ? this.options.searchRequestTimeoutMs : phase === 'verifying' ? this.options.verifyRequestTimeoutMs : this.options.requestTimeoutMs : remaining;
    request.phaseRemainingMs = duration; request.phaseStartedAt = Date.now(); request.searchWaiting = false;
    request.timer = setTimeout(() => {
      if (this.pending.get(id) !== request) return;
      this.emit('log', { level: 'warn', message: `A song exceeded its ${phase} safety deadline. Stopping only that request; other songs can continue.` });
      const error = Object.assign(new Error(`The song's ${phase} stage stopped responding before its safety deadline.`), { code: 'REQUEST_TIMEOUT' });
      error.cleanup = this.stopRequest(id, error);
    }, duration);
  }

  searchWaiting(id, request, progress) {
    if (request.phase !== 'searching' || progress.state !== 'searching') return;
    const waiting = progress.searchQueued === true && ['pacing', 'slot', 'restriction', 'connection'].includes(progress.searchWaitReason) && Number.isFinite(progress.searchWaitUntil);
    if (waiting) {
      if (!request.searchWaiting) request.phaseRemainingMs -= Date.now() - request.phaseStartedAt;
      if (request.phaseRemainingMs <= 0) return;
      request.searchWaiting = true; clearTimeout(request.timer);
      // Only live queue updates suspend the search watchdog. Losing those updates
      // still stops a stranded request, even if the worker heartbeat is healthy.
      request.timer = setTimeout(() => {
        if (this.pending.get(id) !== request) return;
        const error = Object.assign(new Error('The search queue stopped reporting its waiting status.'), { code: 'REQUEST_TIMEOUT' });
        error.cleanup = this.stopRequest(id, error);
      }, this.options.searchQueueHeartbeatMs);
    } else if (request.searchWaiting) this.armRequest(id, request, 'searching', request.phaseRemainingMs);
  }

  downloadWithSignal(signal, ...args) {
    const onProgress = typeof args[4] === "function" ? args.splice(4, 1)[0] : () => {};
    return this.runWithSignal(signal, "download", args, onProgress, args[3]);
  }

  searchQuery(query, timeoutMs, fresh, consumer) {
    return this.runWithSignal(consumer.signal, "query", [query, timeoutMs, fresh, consumer.queueDeadline],
      progress => {
        if (progress.searchQueued) consumer.onQueued(progress);
        else consumer.onStarted();
      }, undefined, consumer.onQueued);
  }

  nativeDecisions(progress = []) {
    const transfers = [];
    const requests = [];
    const updates = new Map(progress.map(item => [item.id, item.progress]));
    for (const [id, request] of this.pending) {
      if (request.type !== 'download') continue;
      transfers.push(id);
      if (!request.decision) continue;
      requests.push(request.decision);
      const update = updates.get(request.decision.id);
      if (update) this.worker?.postMessage({ type: 'decision-progress', decisionId: request.decision.id, progress: update });
    }
    return { transfers, requests };
  }

  answerNativeDecision(id, answer) {
    if (!this.worker || this.closed) return false;
    for (const request of this.pending.values()) {
      if (request.decision?.id !== id) continue;
      this.retireDecision(request);
      this.worker.postMessage({ type: 'decision-answer', decisionId: id, answer });
      return true;
    }
    return false;
  }

  decisionSignal(id) {
    for (const request of this.pending.values())
      if (request.decision?.id === id && !request.signal?.aborted) return request.decisionLifetime?.signal;
    return undefined;
  }

  retireDecision(request) {
    request.decision = null;
    request.decisionLifetime?.abort();
    request.decisionLifetime = null;
  }

  runWithSignal(signal, type, args, onProgress, directory, onConnectionWait) {
    const perform = async () => {
      for (let attempt = 0; attempt < 2; attempt++) {
        throwIfCancelled(signal);
        await this.waitReady(signal, onConnectionWait);
        throwIfCancelled(signal);
        try {
          return await new Promise((resolve, reject) => {
            const id = ++this.requestId;
            const request = { resolve, reject, signal, directory, onProgress, type };
            this.pending.set(id, request);
            this.armRequest(id, request, 'searching');
            if (type === "download") onProgress({ state: "searching", percent: null });
            this.worker.postMessage({ type, id, args });
          });
        } catch (error) {
          if (error.cleanup) await error.cleanup;
          if (error.code !== "WORKER_RESTART" || attempt === 1 || this.closed) throw error;
        }
      }
    };
    // Ticket count and the paced search queue bound queries independently.
    // A transfer that awaits a native decision can keep its transfer slot.
    const result = type === "query" ? perform() : (async () => {
      await this.acquire(signal);
      try { return await perform(); } finally { this.slots--; this.drain(); }
    })();
    if (!signal) return result;
    const abort = () => { this.cancel(signal); };
    signal.addEventListener("abort", abort, { once: true });
    const returned = abortable(result, signal);
    returned.then(() => signal.removeEventListener("abort", abort), () => signal.removeEventListener("abort", abort));
    if (signal.aborted) abort();
    return returned;
  }

  cancel(signal) {
    if (this.cancellations.has(signal)) return this.cancellations.get(signal);
    const active = [...this.pending.entries()].filter(([, request]) => request.signal === signal);
    const completion = Promise.all(active.map(([id]) => this.stopRequest(id, cancelledError())));
    this.cancellations.set(signal, completion);
    return completion;
  }

  stopRequest(id, error) {
    const request = this.pending.get(id);
    if (!request) return Promise.resolve();
    return new Promise(resolve => {
      this.pending.delete(id); this.retireDecision(request); clearTimeout(request.timer);
      const worker = this.worker;
      const timer = setTimeout(() => this.recycleForCancellation(worker), Math.min(this.options.cancelTimeoutMs, this.options.heartbeatTimeoutMs / 2));
      this.cancelling.set(id, { request, worker, resolve, timer });
      request.reject(error);
      if (worker) worker.postMessage({ type: "cancel", id }); else this.finishCancellation(id);
    });
  }

  acquire(signal) {
    return new Promise((resolve, reject) => {
      const item = { signal, resolve, reject, aborted: () => {
        this.waiters = this.waiters.filter(entry => entry !== item);
        reject(cancelledError());
      } };
      if (signal && signal.aborted) { reject(cancelledError()); return; }
      if (signal) signal.addEventListener("abort", item.aborted, { once: true });
      this.waiters.push(item); this.drain();
    });
  }

  drain() {
    while (this.waiters.length && this.slots < this.options.maxConcurrent) {
      const item = this.waiters.shift();
      if (item.signal) item.signal.removeEventListener("abort", item.aborted);
      if (this.closed) { item.reject(new Error("Soulseek was stopped.")); continue; }
      if (item.signal && item.signal.aborted) { item.reject(cancelledError()); continue; }
      this.slots++; item.resolve();
    }
  }

  async finishCancellation(id) {
    const item = this.cancelling.get(id);
    if (!item) return;
    this.cancelling.delete(id); clearTimeout(item.timer);
    if (item.request.temporary) await this.removeTemporary(item.request.temporary);
    item.resolve();
  }

  forgetTemporary(filename) {
    if (!filename || !this.options.transferJournal) return;
    try { this.options.transferJournal.forgetIfMissing(filename); }
    catch (_) { this.emit("log", { level: "warn", message: "A completed temporary-file record could not be updated." }); }
  }

  async removeTemporary(filename) {
    try { await fs.promises.unlink(filename); }
    catch (error) {
      if (error.code !== "ENOENT") {
        this.emit("log", { level: "warn", message: "A stopped transfer's temporary file could not be removed." });
        return;
      }
    }
    this.forgetTemporary(filename);
  }

  async recycleForCancellation(worker) {
    if (!worker || this.worker !== worker) return;
    this.worker = null;
    this.notify("restarting", "A transfer did not acknowledge cancellation. Reconnecting Soulseek; other interrupted songs will retry.");
    const temporary = [];
    for (const request of this.pending.values()) {
      this.retireDecision(request);
      clearTimeout(request.timer); if (request.temporary) temporary.push(request.temporary);
      request.reject(Object.assign(new Error("The transfer worker was reconnected."), { code: "WORKER_RESTART" }));
    }
    this.pending.clear();
    await worker.terminate().catch(() => {});
    for (const filename of temporary) await this.removeTemporary(filename);
    for (const [id, item] of this.cancelling) if (item.worker === worker) await this.finishCancellation(id);
    if (!this.closed) this.restartTimer = setTimeout(() => this.start(), this.options.restartDelayMs);
  }

  grantFinalGrace(signal) {
    for (const [id, request] of this.pending) if (request.signal === signal && this.worker) this.worker.postMessage({ type: "final-grace", id });
  }

  waitForCancellation(signal) { return this.cancellations.get(signal) || Promise.resolve(); }

  getStatus() {
    return { state: this.state, restarts: this.restarts, lastHeartbeat: this.lastHeartbeat ? new Date(this.lastHeartbeat).toISOString() : null, requestPending: this.pending.size > 0, activeRequests: this.pending.size, ...this.stats, networkPause: this.networkPause || null };
  }

  async close() {
    this.closed = true;
    this.drain();
    clearInterval(this.watchdog);
    clearTimeout(this.restartTimer);
    clearTimeout(this.networkTimer);
    const temporary = [...this.pending.values()].filter(request => request.temporary).map(request => request.temporary);
    for (const request of this.pending.values()) { this.retireDecision(request); clearTimeout(request.timer); request.reject(new Error("Soulseek was stopped.")); }
    this.pending.clear();
    const worker = this.worker;
    this.worker = null;
    this.notify("stopped");
    if (worker) await worker.terminate();
    for (const filename of temporary) await this.removeTemporary(filename);
    for (const id of this.cancelling.keys()) await this.finishCancellation(id);
  }
}

module.exports = { SoulseekWorkerClient };
