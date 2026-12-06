const { parentPort } = require('node:worker_threads');
const tasks = new Map();
parentPort.postMessage({ type: 'ready' });
setInterval(() => parentPort.postMessage({ type: 'heartbeat', ready: true, stats: {} }), 15);
parentPort.on('message', message => {
  if (message.type === 'cancel') {
    const timers = tasks.get(message.id) || []; for (const timer of timers) { clearTimeout(timer); clearInterval(timer); }
    tasks.delete(message.id); parentPort.postMessage({ type: 'cancelled', id: message.id }); return;
  }
  if (message.type !== 'download') return;
  const timers = []; tasks.set(message.id, timers);
  const progress = state => parentPort.postMessage({ type: 'progress', id: message.id, progress: { state, percent: 1 } });
  progress('searching');
  if (message.args[0] === 'expire-search') return;
  if (message.args[0] === 'expire-download') { progress('downloading'); timers.push(setInterval(() => progress('downloading'), 10)); return; }
  timers.push(setTimeout(() => {
    progress('downloading');
    timers.push(setTimeout(() => {
      parentPort.postMessage({ type: 'result', id: message.id, result: { path: 'simulated.mp3', status: 'downloaded' } }); tasks.delete(message.id);
    }, 70));
  }, 130));
});
