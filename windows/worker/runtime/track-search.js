const { normalise, titleParts, sourceKey, rankCandidates, rankReviewCandidates } = require('./track-match');
const { enrich } = require('./search-metadata');
const { cancelledError, throwIfCancelled } = require('./cancellation');
const { SearchPacer } = require('./search-pacer');
const { latinFold } = require('./latin-aliases');

function queriesFor(track) {
  const parts = titleParts(track.title);
  const cleanArtist = normalise(track.artist), cleanTitle = parts.core;
  const cleanVersion = parts.variants;
  const fallbackArtist = latinFold(cleanArtist), fallbackTitle = latinFold(cleanTitle), fallbackVersion = latinFold(cleanVersion);
  const versionedTitle = [fallbackTitle, fallbackVersion].filter(Boolean).join(' ');
  const queries = [
    // Keep this first and untouched: exact Unicode spellings before any alias.
    { kind: 'Artist and title', query: `${track.artist} ${track.title}`, ms: 3500 },
    { kind: fallbackArtist !== cleanArtist || fallbackTitle !== cleanTitle || fallbackVersion !== cleanVersion ? 'ASCII artist and title fallback' : 'Simplified artist and title', query: `${fallbackArtist} ${versionedTitle}`, ms: 3500 },
    ...(fallbackTitle.length >= 8 ? [{ kind: 'Title with artist cross-check', query: fallbackTitle, ms: 3500 }] : []),
    ...(fallbackVersion ? [{ kind: 'Remix/version title with artist cross-check', query: versionedTitle, ms: 3500 }] : []),
    { kind: 'Artist catalogue', query: cleanArtist, ms: 4500 },
    ...(fallbackArtist !== cleanArtist ? [{ kind: 'ASCII artist catalogue fallback', query: fallbackArtist, ms: 4500 }] : []),
    ...(track.album && normalise(track.album).length >= 8 && !/^(greatest hits|the best of|best of|singles|various artists|unknown album)$/.test(normalise(track.album))
      ? [{ kind: 'Album with artist cross-check', query: latinFold(normalise(track.album)), ms: 3500 }] : []),
  ];
  const seen = new Set();
  return queries.filter(item => { const key = item.query.trim().toLowerCase(); if (!key || seen.has(key)) return false; seen.add(key); return true; });
}

class TrackSearch {
  constructor(client, { concurrency = 6, maxResults = 5000, maxCachedResults = 20000, maxQueries = 40, maxMs = 28000, maxQueueMs = 90000, scale = 1, pacer = new SearchPacer() } = {}) {
    this.client = client; this.concurrency = concurrency; this.maxResults = maxResults; this.maxCachedResults = maxCachedResults;
    this.maxQueries = maxQueries; this.maxMs = maxMs; this.maxQueueMs = maxQueueMs; this.scale = scale; this.cache = new Map(); this.inflight = new Map(); this.queue = []; this.active = 0; this.completed = 0;
    this.pacer = pacer; this.pacedQueues = pacer.intervalMs > 0; this.connected = true; this.wakeTimer = null;
  }
  getStatus() { return { active: this.active, queued: this.queue.length, cachedQueries: this.cache.size, completedQueries: this.completed, concurrency: this.concurrency, characterAliases: 1, ...this.pacer.snapshot() }; }
  forConsumer(entry, consumer, joined) {
    entry.consumers.push(consumer);
    if (entry.startedAt === undefined && consumer.onQueued) consumer.onQueued(this.queueInfo(entry));
    else if (entry.startedAt !== undefined && consumer.onStarted) consumer.onStarted();
    return entry.promise.then(value => ({ results: value.results, queuedMs: Math.max(0, value.startedAt - joined),
      queryMs: Math.max(0, value.completedAt - Math.max(joined, value.startedAt)), cacheHit: false }));
  }
  search(query, ms, fresh, consumer = {}) {
    const key = query.toLowerCase();
      const cached = this.cache.get(key);
    if (!fresh && cached && cached.expires > Date.now()) return Promise.resolve({ results: cached.results, queuedMs: 0, queryMs: 0, cacheHit: true });
    const joined = Date.now();
    if (this.inflight.has(key)) return this.forConsumer(this.inflight.get(key), consumer, joined);
    let resolve, reject;
    const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
    const entry = { query, ms, promise, resolve, reject, consumers: [] };
    const viewed = this.forConsumer(entry, consumer, joined);
    this.inflight.set(key, entry); this.queue.push(entry); this.drain();
    promise.finally(() => { if (this.inflight.get(key) === entry) this.inflight.delete(key); }).catch(() => {});
    return viewed;
  }
  queueInfo(task) {
    const position = Math.max(0, this.queue.indexOf(task));
    const policy = this.pacer.snapshot();
    const reason = !this.connected ? 'connection' : policy.pausedUntil ? 'restriction' : this.active >= this.concurrency ? 'slot' : 'pacing';
    return { searchWaitReason: reason, searchQueuePosition: position + 1,
      searchWaitUntil: Math.max(Date.now(), policy.nextStartAt) + position * this.pacer.intervalMs };
  }
  drain() {
    clearTimeout(this.wakeTimer); this.wakeTimer = null;
    this.queue = this.queue.filter(task => {
      const alive = task.consumers.filter(item => !(item.signal && item.signal.aborted));
      if (alive.some(item => !item.queueDeadline || item.queueDeadline > Date.now())) return true;
      task.reject(alive.length ? Object.assign(new Error('Waiting for a search slot reached its limit.'), { code: 'SEARCH_QUEUE_TIMEOUT' }) : cancelledError());
      return false;
    });
    while (this.active < this.concurrency && this.queue.length) {
      if (!this.connected || this.pacer.waitMs() > 0) break;
      const task = this.queue.shift();
      const alive = task.consumers.filter(item => !(item.signal && item.signal.aborted));
      if (!alive.some(item => !item.queueDeadline || item.queueDeadline > Date.now())) {
        task.reject(alive.length ? Object.assign(new Error('Waiting for a search slot reached its limit.'), { code: 'SEARCH_QUEUE_TIMEOUT' }) : cancelledError()); continue;
      }
      try { if (!this.pacer.reserve()) { this.queue.unshift(task); break; } }
      catch (_) { task.reject(Object.assign(new Error('Search pacing could not be saved. No new query was sent; check the server log and saved search policy.'), { code: 'SEARCH_POLICY_ERROR' })); continue; }
      task.startedAt = Date.now();
      for (const item of alive) if (item.onStarted) item.onStarted();
      this.active++;
      let done = false;
      const finish = (error, results) => {
        if (done) return; done = true; clearTimeout(watchdog); this.active--;
        if (error) task.reject(error);
        else {
          const safe = (Array.isArray(results) ? results : []).slice(0, this.maxResults).map(enrich);
          this.cache.delete(task.query.toLowerCase()); this.cache.set(task.query.toLowerCase(), { results: safe, expires: Date.now() + (safe.length ? 90000 : 8000) });
          let count = [...this.cache.values()].reduce((sum, entry) => sum + entry.results.length, 0);
          while (this.cache.size > this.maxQueries || count > this.maxCachedResults) { const first = this.cache.keys().next().value; count -= this.cache.get(first).results.length; this.cache.delete(first); }
          this.completed++;
          task.resolve({ results: safe, startedAt: task.startedAt, completedAt: Date.now() });
        }
        this.drain();
      };
      const watchdog = setTimeout(() => finish(Object.assign(new Error('Search source did not respond.'), { code: 'SEARCH_TIMEOUT' })), task.ms + 1500 * this.scale);
      try { this.client.search({ req: task.query, timeout: task.ms }, finish); } catch (error) { finish(error); }
    }
    for (const task of this.queue) for (const item of task.consumers) {
      if (!(item.signal && item.signal.aborted) && item.onQueued) item.onQueued(this.queueInfo(task));
    }
    if (this.queue.length) this.wakeTimer = setTimeout(() => this.drain(), Math.max(1, Math.min(1000, this.pacer.waitMs() || 1000)));
  }
  async find({ track, preference, context, busy, signal, onProgress = () => {}, approvedSource, maxMs }) {
    throwIfCancelled(signal);
    let queryMs = 0, queuedMs = 0;
    const wallDeadline = Date.now() + Math.min(this.pacedQueues ? Infinity : this.maxMs + this.maxQueueMs, maxMs === undefined ? Infinity : maxMs);
    const details = context.searchDetails || (context.searchDetails = []);
    const freshSourcesOnly = !!context.forceFresh;
    context.forceFresh = false;
    const collected = new Map((context.results || []).map(result => [sourceKey(result), result]));
    const reviewCollected = new Map((context.reviewResults || []).map(result => [sourceKey(result), result]));
    if (freshSourcesOnly) collected.clear();
    const unavailable = result => context.excludedPeers.has(String(result.user || '').trim().toLowerCase()) || busy.has(`${result.user}_${result.file}`);
    const ranked = () => rankCandidates([...collected.values()], track, preference, track.feedback || {}, unavailable);
    const reviewRanked = () => rankReviewCandidates([...collected.values(), ...reviewCollected.values()], track, preference, track.feedback || {}, unavailable);
    const choose = () => {
      const all = ranked().filter(item => item.source.slots === true);
      const approved = approvedSource && reviewRanked().find(item => sourceKey(item.source) === sourceKey(approvedSource) && item.source.slots === true && item.score >= 60);
      return approved || all.find(item => item.score >= 90);
    };
    let best = choose(); if (best) return { selected: best.source, match: best };
    let successes = 0, failures = 0, completedPlans = 0;
    const plans = queriesFor(track);
    for (let index = 0; index < plans.length; index++) {
      throwIfCancelled(signal);
      const plan = plans[index], queryLeft = this.maxMs - queryMs, queueLeft = this.pacedQueues ? Infinity : this.maxQueueMs - queuedMs;
      const remaining = Math.min(queryLeft + queueLeft, wallDeadline - Date.now());
      if (remaining <= 0 || queryLeft <= 0 || queueLeft <= 0) break;
      const queuedAt = Date.now();
      const progress = (waiting, info = {}) => onProgress({ state: 'searching', percent: null,
        message: `${waiting ? info.searchWaitReason === 'restriction' || info.searchWaitReason === 'connection' ? 'Waiting for Soulseek to reconnect safely. ' : 'Waiting for the shared search allowance. ' : ''}${plan.kind} · search ${index + 1}/${plans.length}`,
        searchQuery: plan.query, searchStage: plan.kind, searchQueued: waiting, searchWaitReason: waiting ? info.searchWaitReason : '',
        searchWaitUntil: waiting ? info.searchWaitUntil : null, searchQueuePosition: waiting ? info.searchQueuePosition : null,
        searchQueryMs: queryMs, searchQueuedMs: queuedMs + (waiting ? Math.max(0, Date.now() - queuedAt) : 0), searchDetails: details.slice(-20) });
      progress(false);
      try {
        const fresh = freshSourcesOnly || (index === 0 && (!!context.lastError || !!approvedSource || !!(track.feedback && track.feedback.rejected && track.feedback.rejected.length)));
        const started = Date.now();
        const response = await this.wait(this.search(plan.query, Math.max(1, Math.min(plan.ms * this.scale, queryLeft, remaining)), fresh,
          { signal, queueDeadline: Math.min(Date.now() + queueLeft, wallDeadline), onQueued: info => progress(true, info), onStarted: () => progress(false) }), signal, remaining);
        const results = response.results;
        queryMs += response.queryMs; queuedMs += response.queuedMs; completedPlans++;
        successes++;
        // A broad artist search must not fill the pool with weak results and
        // crowd out a strong match returned by a later, more precise query.
        const merged = new Map(collected);
        for (const result of results) merged.set(sourceKey(result), result);
        for (const result of results) reviewCollected.set(sourceKey(result), result);
        const retained = rankCandidates([...merged.values()], track, preference, track.feedback || {})
          .sort((a, b) => Number(b.source.slots === true) - Number(a.source.slots === true) || b.score - a.score).slice(0, this.maxResults);
        collected.clear();
        for (const item of retained) collected.set(sourceKey(item.source), item.source);
        context.results = [...collected.values()];
        const retainedReviews = reviewRanked().slice(0, this.maxResults).map(item => item.source);
        reviewCollected.clear();
        for (const result of retainedReviews) reviewCollected.set(sourceKey(result), result);
        context.reviewResults = [...reviewCollected.values()];
        details.push({ stage: plan.kind, query: plan.query, sources: results.length, queryMs: response.queryMs, queuedMs: response.queuedMs, cacheHit: response.cacheHit, elapsedMs: Date.now() - started });
        progress(false);
        best = choose(); if (best) return { selected: best.source, match: { ...best, query: plan.query } };
      } catch (error) { if (error.code === 'CANCELLED' && signal && signal.aborted) throw error; failures++; completedPlans++; details.push({ stage: plan.kind, query: plan.query, error: error.code || 'SEARCH_ERROR' }); }
    }
    const shortlist = ranked();
    const candidates = shortlist.filter(item => item.source.slots === true).slice(0, 3);
    if (candidates.length) return { candidates };
    if (shortlist.length) throw Object.assign(new Error('Matching versions were found, but their peers currently have no free download slots. Try again later.'), { code: 'PEERS_BUSY' });
    const reviewCandidates = reviewRanked().slice(0, 3);
    if (reviewCandidates.length) return { candidates: reviewCandidates, reviewOnly: true };
    if (completedPlans < plans.length || failures) throw Object.assign(new Error('The search could not complete all fallback queries within its waiting/response limits. This song has not been fully checked; try again later.'), { code: 'SEARCH_INCOMPLETE' });
    throw Object.assign(new Error(context.lastError ? `No different suitable peer is available. Last error: ${context.lastError.message}` : 'No sufficiently confident match after checking artist/title, artist catalogue and other available query variants.'), { code: context.lastError ? 'NO_ALTERNATIVE_PEER' : 'NOT_FOUND' });
  }
  wait(promise, signal, ms) {
    return new Promise((resolve, reject) => {
      const cleanup = () => { clearTimeout(timer); if (signal) signal.removeEventListener('abort', abort); };
      const abort = () => { cleanup(); reject(cancelledError()); };
      const timer = Number.isFinite(ms) ? setTimeout(() => { cleanup(); reject(Object.assign(new Error('Search budget ended.'), { code: 'SEARCH_TIMEOUT' })); }, Math.max(1, ms)) : null;
      if (signal) signal.addEventListener('abort', abort, { once: true });
      promise.then(value => { cleanup(); resolve(value); }, error => { cleanup(); reject(error); });
      if (signal && signal.aborted) abort();
    });
  }
}
module.exports = { TrackSearch, queriesFor };
