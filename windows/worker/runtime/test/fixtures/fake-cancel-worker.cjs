const { parentPort, workerData } = require('node:worker_threads');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
let ready = !workerData.delayReady;
const held = new Map();
if (ready) parentPort.postMessage({ type: 'ready' });
else setTimeout(() => { ready = true; parentPort.postMessage({ type: 'ready' }); }, workerData.delayReady);
setInterval(() => parentPort.postMessage({ type: 'heartbeat', ready, stats: {} }), 30);
parentPort.on('message', message => {
  if (message.type === 'cancel') {
    const temporary = held.get(message.id);
    if (temporary) { try { fs.unlinkSync(temporary); } catch (_) {} held.delete(message.id); }
    parentPort.postMessage({ type: 'cancelled', id: message.id }); return;
  }
  if (message.type !== 'download') return;
  const [artist, title, preference, directory] = message.args;
  if (artist === 'hold' || (artist === 'recover' && !fs.existsSync(workerData.marker))) {
    if (workerData.marker) fs.writeFileSync(workerData.marker, 'fixture');
    const temporary = path.join(directory, `.Song.mp3.${crypto.randomUUID()}.partial`);
    fs.writeFileSync(temporary, 'incomplete fixture');
    parentPort.postMessage({ type: 'temporary', id: message.id, path: temporary });
    if (artist === 'recover') { while (true) {} }
    held.set(message.id, temporary); return;
  }
  const filename = path.join(directory, `${artist} - ${title}.mp3`);
  fs.writeFileSync(filename, 'complete fixture');
  parentPort.postMessage({ type: 'result', id: message.id, result: { path: filename, status: 'downloaded' } });
});
