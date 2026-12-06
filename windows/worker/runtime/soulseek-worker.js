const { parentPort, workerData } = require("node:worker_threads");
const getStats = require("./soulseek-compat").installCompatibility();
const Slsk = require("./slsk");
const client = new Slsk(workerData.username, workerData.password, { pacing: workerData.searchPacing,
  reconnectDelayMs: workerData.reconnectDelayMs,
  onNetworkPause: details => parentPort.postMessage({ type: 'network-pause', ...details }) });
let wasReady = false;
const temporaryAcks = new Map();
const controls = new Map();

setInterval(() => {
  const ready = Boolean(client.client);
  parentPort.postMessage({ type: "heartbeat", ready, stats: { ...getStats(), searches: client.searcher ? client.searcher.getStatus() : { active: 0, queued: 0, concurrency: 6, ...client.pacer && client.pacer.snapshot() } } });
  if (ready && !wasReady) parentPort.postMessage({ type: "ready" });
  wasReady = ready;
}, 1000);

parentPort.on("message", async message => {
  if (message.type === "temporary-ack") {
    const acknowledge = temporaryAcks.get(message.id);
    if (acknowledge) { temporaryAcks.delete(message.id); acknowledge(); }
    return;
  }
  if (message.type === "cancel") {
    const control = controls.get(message.id);
    if (control) control.controller.abort();
    else parentPort.postMessage({ type: "cancelled", id: message.id });
    return;
  }
  if (message.type === "final-grace") {
    const control = controls.get(message.id);
    if (control && control.budget && control.budget.grantFinalGrace()) control.report();
    return;
  }
  if (message.type !== "download") return;
  const control = { controller: new AbortController() };
  controls.set(message.id, control);
  try {
    const [artist, title, preference, directory, existingAction, track] = message.args;
    const result = await client.download(artist, title, preference, directory, temporary => new Promise((resolve, reject) => {
      const timer = setTimeout(() => { temporaryAcks.delete(message.id); reject(new Error("Could not register the temporary download file.")); }, 5000);
      temporaryAcks.set(message.id, () => { clearTimeout(timer); resolve(); });
      parentPort.postMessage({ type: "temporary", id: message.id, path: temporary });
    }), progress => parentPort.postMessage({ type: "progress", id: message.id, progress }), existingAction,
    { signal: control.controller.signal, timing: workerData.timing, tickMs: workerData.tickMs, track,
      onBudget: (budget, report) => { control.budget = budget; control.report = report; } });
    parentPort.postMessage({ type: "result", id: message.id, result });
  } catch (error) {
    parentPort.postMessage({ type: "result", id: message.id, error: error.message || String(error), errorCode: error.code });
  } finally { controls.delete(message.id); if (control.controller.signal.aborted) parentPort.postMessage({ type: "cancelled", id: message.id }); }
});
parentPort.postMessage({ type: "started" });
