const { parentPort, workerData } = require('node:worker_threads');
const fs = require('node:fs');
const timers = new Map();
let restricted = false;
if (workerData.backoffMarker) {
  const attempts = fs.existsSync(workerData.backoffMarker) ? JSON.parse(fs.readFileSync(workerData.backoffMarker)) : [];
  restricted = attempts.length < 2; attempts.push(workerData.reconnectDelayMs); fs.writeFileSync(workerData.backoffMarker, JSON.stringify(attempts));
}
if (workerData.marker) {
  const starts = fs.existsSync(workerData.marker) ? JSON.parse(fs.readFileSync(workerData.marker)) : [];
  restricted = starts.length === 0; starts.push(Date.now()); fs.writeFileSync(workerData.marker, JSON.stringify(starts));
}
if (!(workerData.backoffMarker && restricted)) parentPort.postMessage({ type: 'ready' });
setInterval(() => parentPort.postMessage({ type: 'heartbeat', ready: !(workerData.backoffMarker && restricted), stats: {} }), 15);
if (workerData.backoffMarker && restricted) parentPort.postMessage({ type: 'network-pause', until: Date.now() + 60, reason: 'Fixture failed login', reconnect: true, kind: 'connection' });
parentPort.on('message', message => {
  if (message.type === 'cancel') { for (const timer of timers.get(message.id) || []) { clearTimeout(timer); clearInterval(timer); } timers.delete(message.id); parentPort.postMessage({ type: 'cancelled', id: message.id }); return; }
  if (message.type !== 'download') return;
  const list = []; timers.set(message.id, list);
  const progress = value => parentPort.postMessage({ type: 'progress', id: message.id, progress: value });
  const queued = () => progress({ state: 'searching', searchQueued: true, searchWaitReason: 'pacing', searchWaitUntil: Date.now() + 1000 });
  queued();
  if (message.args[0] === 'stranded') return;
  list.push(setInterval(queued, 20));
  if (message.args[0] === 'cooldown' && restricted) { parentPort.postMessage({ type: 'network-pause', until: Date.now() + 180, reason: 'Fixture restriction', reconnect: true }); return; }
  list.push(setTimeout(() => {
    clearInterval(list[0]); progress({ state: 'searching', searchQueued: false });
    list.push(setTimeout(() => { progress({ state: 'downloading' }); list.push(setTimeout(() => parentPort.postMessage({ type: 'result', id: message.id, result: { status: 'downloaded' } }), 30)); }, 50));
  }, 240));
});
