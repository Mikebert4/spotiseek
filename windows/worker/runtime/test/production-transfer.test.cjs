const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const crypto = require('node:crypto');
const Module = require('node:module');
const { once } = require('node:events');
const { getEventListeners } = require('node:events');
const { createFileTransfer } = require('../transfer-adapter');
const stack = require('slsk-client/lib/stack');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

test('the production download session supports ten real local streams and cancels one without stopping the other nine', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-production-parallel-'));
  const payload = Buffer.alloc(100, 7); const sockets = new Set(); const timers = new Set();
  const listener = net.createServer(socket => {
    sockets.add(socket); socket.on('close', () => sockets.delete(socket)); socket.on('error', () => {});
    socket.once('data', data => {
      const token = data.subarray(0, 4).toString('hex'); const transfer = stack.downloadTokens[token];
      socket.write(Buffer.concat([data.subarray(0, 4), payload.subarray(0, 20)]));
      if (transfer.file.includes('Hold')) return;
      const timer = setTimeout(() => { timers.delete(timer); if (!socket.destroyed) socket.write(payload.subarray(20)); }, 100);
      timers.add(timer);
    });
  });
  listener.listen(0, '127.0.0.1'); await once(listener, 'listening');
  const factory = createFileTransfer({ stack, messageFactory: { to: { peer: { pierceFw: token => ({ getBuff: () => Buffer.from(token, 'hex') }) } } } });
  const nativeClient = {
    search({ req }, callback) { setImmediate(() => callback(null, [{ user: 'fixture-peer', file: `${req}.mp3`, size: 100, slots: true, speed: 100 }])); },
    download({ file, path: filename }, callback, stream) {
      const token = crypto.randomBytes(4).toString('hex');
      stack.downloadTokens[token] = { user: file.user, file: file.file, size: file.size };
      stack.download[`${file.user}_${file.file}`] = { path: filename, cb: callback, stream };
      factory('127.0.0.1', listener.address().port, token, file.user, false);
    },
  };
  const filename = require.resolve('../slsk'); const loaded = new Module(filename, module); loaded.filename = filename; loaded.paths = Module._nodeModulePaths(path.dirname(filename));
  loaded.require = name => name === 'slsk-client' ? { connect(options, callback) { callback(null, nativeClient); } }
    : name === './download-paths' ? { ...require('../download-paths'), likedSongsDirectory: root }
    : Module.prototype.require.call(loaded, name);
  loaded._compile(fs.readFileSync(filename, 'utf8'), filename);
  const client = new loaded.exports('dummy', 'dummy', { pacing: { filename: null, intervalMs: 0 } });
  const controller = new AbortController(); const progress = new Map();
  try {
    const requests = Array.from({ length: 10 }, (_, i) => {
      const artist = i ? `Artist${i}` : 'Hold';
      return client.download(artist, 'Song', '.mp3', root, () => {}, update => progress.set(artist, update), 'copy', { signal: i ? undefined : controller.signal }).catch(error => error);
    });
    const deadline = Date.now() + 5000;
    while (![...progress.values()].filter(update => update.receivedBytes > 0).length || progress.size < 10) { if (Date.now() > deadline) throw new Error('Streams did not start'); await delay(5); }
    controller.abort();
    const results = await Promise.all(requests);
    assert.equal(results[0].code, 'CANCELLED'); assert.ok(results.slice(1).every(result => result.status === 'downloaded'));
    assert.equal(fs.existsSync(path.join(root, 'Hold - Song.mp3')), false);
    assert.equal(fs.readdirSync(root).filter(name => name.endsWith('.partial')).length, 0);
    for (let i = 1; i < 10; i++) assert.deepEqual(fs.readFileSync(path.join(root, `Artist${i} - Song.mp3`)), payload);
    assert.equal(client.activeSources.size, 0); assert.equal(Object.keys(stack.download).length, 0); assert.equal(Object.keys(stack.downloadTokens).length, 0);
  } finally { for (const timer of timers) clearTimeout(timer); for (const socket of sockets) socket.destroy(); await new Promise(resolve => listener.close(resolve)); }
});

test('a synchronous search failure removes its cancellation listener and search watchdog', async () => {
  const { downloadSong } = require('../download-session');
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-search-failure-'));
  const controller = new AbortController(); const busy = new Set();
  await assert.rejects(downloadSong({ client: { search() { throw new Error('Connection unavailable'); } }, selectResult: () => null,
    busy, artist: 'Artist', title: 'Song', preference: '.mp3', directory: root, options: { signal: controller.signal } }), /Connection unavailable/);
  assert.equal(getEventListeners(controller.signal, 'abort').length, 0); assert.equal(busy.size, 0);
});
