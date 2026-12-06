const { parentPort, workerData } = require('node:worker_threads');
const fs = require('node:fs');
parentPort.postMessage({ type: 'ready' });
setInterval(() => parentPort.postMessage({ type: 'heartbeat', ready: true, stats: { cachedRequests: 1, cacheLimit: 10000 } }), 30);
if (workerData.crashOnStart) setTimeout(() => process.exit(1), 10);
parentPort.on('message', message => {
  if (message.type !== 'download') return;
  if (message.args[0] === 'hang') { while (true) {} }
  if (message.args[0] === 'recover' && !fs.existsSync(workerData.marker)) {
    fs.writeFileSync(workerData.marker, 'fixture');
    while (true) {}
  }
  if (message.args[0] === 'error') parentPort.postMessage({ type: 'result', id: message.id, error: 'fixture transfer error' });
  else parentPort.postMessage({ type: 'result', id: message.id, result: { path: 'fixture.mp3', status: 'downloaded' } });
});
