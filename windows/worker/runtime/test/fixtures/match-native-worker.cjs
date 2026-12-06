const fs = require('node:fs');
const { workerData } = require('node:worker_threads');
const pathsFile = require.resolve('../../download-paths'); const paths = require(pathsFile);
require.cache[pathsFile].exports = { ...paths, likedSongsDirectory: workerData.fixtureRoot };
const clientFile = require.resolve('slsk-client'); require(clientFile);
const sources = () => [
  { user: 'ReviewPeer', file: 'ReviewArtist - Song.mp3', duration: 212, slots: true, size: 100, speed: 100 },
  ...(fs.existsSync(workerData.newSourceMarker) ? [{ user: 'BetterPeer', file: 'ReviewArtist - Song (Original Mix).mp3', duration: 200, slots: true, size: 100, speed: 100 }] : []),
];
require.cache[clientFile].exports = { connect(options, callback) { callback(null, {
  search({ req }, done) { setImmediate(() => done(null, sources())); },
  download({ file, path: filename }, done, stream) {
    const data = Buffer.alloc(100, file.user === 'ReviewPeer' ? 7 : 9);
    fs.writeFileSync(filename, data); stream.push(data); setImmediate(() => done(null));
  },
}); } };
Object.assign(require('node:worker_threads').workerData, { searchPacing: { intervalMs: 0, filename: null } });
require('../../soulseek-worker');
