const fs = require('node:fs');
const { workerData } = require('node:worker_threads');
const pathsFile = require.resolve('../../download-paths');
const paths = require(pathsFile);
require.cache[pathsFile].exports = { ...paths, likedSongsDirectory: workerData.fixtureRoot };
const clientFile = require.resolve('slsk-client');
require(clientFile);
const native = {
  search({ req }, callback) {
    setImmediate(() => callback(null, ['A', 'B', 'C', 'D', 'E'].map((user, index) => ({ user, file: `${req}.mp3`, slots: true, size: 100, speed: 100 - index }))));
  },
  download({ file, path: filename }, callback, stream) {
    fs.writeFileSync(filename, 'simulated incomplete source');
    if (file.user === 'A' || file.file.includes('AlwaysFail')) { setImmediate(() => callback(new Error('Peer error'))); return; }
    if (file.file.includes('HoldAfterRetry')) return;
    setImmediate(() => { fs.writeFileSync(filename, Buffer.alloc(100, 7)); stream.push(Buffer.alloc(100, 7)); callback(null); });
  },
};
require.cache[clientFile].exports = { connect(options, callback) { callback(null, native); } };
Object.assign(require('node:worker_threads').workerData, { searchPacing: { intervalMs: 0, filename: null } });
require('../../soulseek-worker');
