// Installed-app smoke fixture. Replaces only the Soulseek worker in a test installation.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { parentPort, workerData } = require('node:worker_threads');

const root = process.env.SPOTIFYSEEK_DATA_ROOT;
if (!root || !path.isAbsolute(root) || path.resolve(os.homedir()) !== root ||
    fs.readFileSync(path.join(root, 'fixture-data.txt'), 'utf8').trim() !== 'installed synthetic only' ||
    !['fixture-user', 'fixture-updated'].includes(workerData.username) ||
    workerData.password !== 'fixture-password' ||
    'SPOTIFY_CLIENT_ID' in process.env || 'SPOTIFY_CLIENT_SECRET' in process.env) {
  throw new Error('The installed worker was not launched with an isolated fixture environment.');
}

fs.writeFileSync(path.join(root, 'fixture-worker-settings.txt'),
  workerData.username === 'fixture-updated' ? 'updated' : 'original');
fs.writeFileSync(path.join(root, 'fixture-default-folder.txt'), process.env.SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER ?? '');
fs.writeFileSync(path.join(root, 'fixture-worker.pid'), String(process.pid));
parentPort.on('message', () => { throw new Error('Unexpected Soulseek request during installed first-run smoke.'); });
parentPort.postMessage({ type: 'ready' });
setInterval(() => parentPort.postMessage({ type: 'heartbeat', ready: true }), 250);
