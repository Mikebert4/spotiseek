const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const crypto = require('node:crypto');
const { once, getEventListeners } = require('node:events');
const { downloadSong } = require('../download-session');
const { TransferBudget } = require('../transfer-budget');
const { createFileTransfer } = require('../transfer-adapter');
const { ServerStatus, isRetryableErrorCode } = require('../server-status');
const stack = require('slsk-client/lib/stack');
const peer = (user, file = 'Song.mp3') => ({ user, file, fileType: '.mp3', size: 100, slots: true, speed: 10 });
const choose = results => results[0] || null;
const rootFor = () => fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-peer-retry-'));
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

function fixture({ results = [peer('A'), peer('B'), peer('C'), peer('D'), peer('E')], fail = () => false, localCode, searchResults, onDownload } = {}) {
  const root = rootFor(); const requests = []; const updates = []; const temporary = []; let searches = 0;
  const busy = new Set();
  const client = {
    search(options, callback) { searches++; callback(null, searchResults ? searchResults(searches) : results); },
    download({ file, path: filename }, callback, stream) {
      requests.push(file.user);
      assert.ok(temporary.slice(0, -1).every(file => !fs.existsSync(file)), 'the old partial must be removed before a retry');
      if (onDownload) return onDownload({ file, filename, callback, stream, requests });
      fs.writeFileSync(filename, 'partial from failed peer');
      if (localCode) { callback(Object.assign(new Error('Local write failed'), { code: localCode })); return; }
      if (fail(file.user)) { callback(new Error('Peer error')); return; }
      fs.writeFileSync(filename, Buffer.alloc(100, 8)); stream.push(Buffer.alloc(100, 8)); callback(null);
    },
  };
  const run = options => downloadSong({ client, selectResult: choose, busy, artist: 'Artist', title: 'Song', preference: '.mp3', directory: root,
    onTemporaryFile: filename => temporary.push(filename), onProgress: update => updates.push(update), options });
  return { root, requests, updates, temporary, busy, run, searches: () => searches };
}

test('peer errors use a different username on every retry, reuse search results and succeed on the fourth peer', async () => {
  const f = fixture({ fail: user => user !== 'D' });
  const result = await f.run();
  assert.deepEqual(f.requests, ['A', 'B', 'C', 'D']); assert.equal(f.searches(), 1); assert.equal(result.attempts, 4);
  assert.equal(result.status, 'downloaded'); assert.equal(path.basename(result.path), 'Artist - Song.mp3');
  assert.equal(fs.statSync(result.path).size, 100); assert.equal(f.busy.size, 0);
  assert.deepEqual(fs.readdirSync(f.root), ['Artist - Song.mp3']);
  assert.ok(f.updates.some(update => update.retryCount === 3 && /Retry 3 of 3/.test(update.message)));
});

test('there are at most three retries after the initial peer error, with no fifth peer attempted', async () => {
  const f = fixture({ fail: () => true });
  await assert.rejects(f.run(), error => error.code === 'PEER_ERROR' && /four different-peer attempts/.test(error.message));
  assert.deepEqual(f.requests, ['A', 'B', 'C', 'D']); assert.equal(f.busy.size, 0); assert.deepEqual(fs.readdirSync(f.root), []);
});

test('another file from a failed peer, including a case variant of that peer, is never a different-peer retry', async () => {
  const f = fixture({ results: [peer('A'), peer('A', 'Another.mp3'), peer('a', 'Third.mp3'), peer('B')], fail: user => user.toLowerCase() === 'a' });
  assert.equal((await f.run()).attempts, 2); assert.deepEqual(f.requests, ['A', 'B']);
});

test('when cached alternatives are exhausted, one bounded fresh search can discover a new peer', async () => {
  const f = fixture({ searchResults: count => count === 1 ? [peer('A')] : [peer('A'), peer('B')], fail: user => user === 'A' });
  assert.equal((await f.run()).attempts, 2); assert.deepEqual(f.requests, ['A', 'B']); assert.equal(f.searches(), 2);
});

test('no available alternative ends with an honest explanation rather than contacting the same peer again', async () => {
  const f = fixture({ results: [peer('A'), peer('A', 'Another.mp3')], fail: () => true });
  await assert.rejects(f.run(), error => error.code === 'NO_ALTERNATIVE_PEER' && /No different peer/.test(error.message));
  assert.deepEqual(f.requests, ['A']); assert.equal(f.searches(), 2); assert.deepEqual(fs.readdirSync(f.root), []);
});

test('local write errors are not retried against unrelated peers', async () => {
  for (const code of ['EACCES', 'ENOSPC', 'ENOENT']) {
    const f = fixture({ localCode: code });
    await assert.rejects(f.run(), error => error.code === code); assert.deepEqual(f.requests, ['A']); assert.deepEqual(fs.readdirSync(f.root), []);
  }
});

test('previously rejected audio bytes are recognised under another filename and the next peer can complete', async () => {
  const bad = Buffer.alloc(100, 8), good = Buffer.alloc(100, 9);
  const f = fixture({ onDownload: ({ file, filename, callback, stream }) => {
    const data = file.user === 'A' ? bad : good; fs.writeFileSync(filename, data); stream.push(data); callback(null);
  } });
  const result = await f.run({ track: { feedback: { hashes: [crypto.createHash('sha256').update(bad).digest('hex')] } } });
  assert.deepEqual(f.requests, ['A', 'B']); assert.equal(result.attempts, 2);
  assert.deepEqual(fs.readFileSync(result.path), good); assert.equal(path.basename(result.path), 'Artist - Song.mp3');
});

test('skip/cancel during a failed peer attempt prevents all subsequent peers and cleans its partial', async () => {
  const controller = new AbortController();
  const f = fixture({ onDownload: ({ filename, callback }) => {
    fs.writeFileSync(filename, 'partial'); controller.abort(); callback(new Error('Peer error'));
  } });
  await assert.rejects(f.run({ signal: controller.signal }), error => error.code === 'CANCELLED');
  assert.deepEqual(f.requests, ['A']); assert.equal(getEventListeners(controller.signal, 'abort').length, 0); assert.deepEqual(fs.readdirSync(f.root), []);
});

test('the song time limit and final grace never reset when a new peer starts', () => {
  let now = 0; const budget = new TransferBudget({ now: () => now }); budget.progress(50);
  now = 200000; budget.beginAttempt(); assert.equal(budget.snapshot().receivedBytes, 0);
  now = 230000; budget.progress(1); assert.equal(budget.snapshot().extended, true); budget.grantFinalGrace();
  const deadline = budget.graceDeadline; now = 240000; budget.beginAttempt(); budget.progress(2);
  assert.equal(budget.graceDeadline, deadline); assert.equal(budget.grantFinalGrace(), false);
  now = deadline; assert.equal(budget.snapshot().error.code, 'FINAL_WINDOW');
  now = 0; const maximum = new TransferBudget({ now: () => now }); now = 239000; maximum.beginAttempt();
  now = 240000; assert.equal(maximum.snapshot().error.code, 'MAX_DURATION');
});

test('the displayed retry reason is logged once and success is counted once after changing peers', () => {
  const status = new ServerStatus(); const job = status.startJob({ playlistName: 'Test', directory: 'fixture', total: 1, tracks: [{ uri: 'song', artist: 'Artist', title: 'Song' }] });
  const row = job.tracks[0]; status.beginTrack(job, row.artist, row.title, row);
  const progress = { state: 'downloading', percent: 20, retryCount: 1, attempt: 2, retryReason: 'Source disconnected', message: 'Retry 1 of 3 with a different peer.' };
  status.trackProgress(job, row, progress); status.trackProgress(job, row, { ...progress, percent: 50 });
  assert.equal(status.logs.filter(entry => entry.message.includes('Retrying with a different peer')).length, 1);
  status.finishTrack(job, { status: 'downloaded', attempts: 2 }, null, row);
  assert.equal(job.failed, 0); assert.equal(job.downloaded, 1); assert.equal(job.processed, 1); assert.equal(row.state, 'complete'); assert.match(row.message, /Completed after 1 different-peer retry/);
});

test('server status exposes retry classification without treating missing songs as transfer failures', () => {
  assert.equal(isRetryableErrorCode('PEERS_BUSY'), true);
  assert.equal(isRetryableErrorCode('PEER_ERROR'), true);
  assert.equal(isRetryableErrorCode('NOT_FOUND'), false);
  const status = new ServerStatus();
  const job = status.startJob({ playlistName: 'Test', directory: 'fixture', total: 1, tracks: [{ uri: 'song', artist: 'Artist', title: 'Song' }] });
  const row = job.tracks[0];
  const error = Object.assign(new Error('Peers are busy'), { code: 'PEERS_BUSY' });
  status.finishTrack(job, null, error, row);
  assert.equal(row.state, 'failed');
  assert.equal(row.errorCode, 'PEERS_BUSY');
  assert.equal(row.retryable, true);
  const missing = status.startJob({ playlistName: 'Missing', directory: 'fixture', total: 1, tracks: [{ uri: 'missing', artist: 'Artist', title: 'Missing' }] });
  const missingRow = missing.tracks[0];
  status.finishTrack(missing, null, Object.assign(new Error('No matching source found'), { code: 'NOT_FOUND' }), missingRow);
  assert.equal(missingRow.state, 'not_found');
  assert.equal(missingRow.retryable, false);
});

test('an actual premature source disconnect retries a different real local socket and completes with unchanged filename', async () => {
  const root = rootFor(); const sockets = new Set(); const timers = new Set(); const attempts = [];
  const payload = Buffer.alloc(100, 42);
  const listener = net.createServer(socket => {
    sockets.add(socket); socket.on('close', () => sockets.delete(socket)); socket.on('error', () => {});
    socket.once('data', data => {
      const token = data.subarray(0, 4).toString('hex'); const transfer = stack.downloadTokens[token];
      socket.write(Buffer.concat([data.subarray(0, 4), payload.subarray(0, 20)]));
      if (transfer.user === 'A') { socket.end(); return; }
      const timer = setTimeout(() => { timers.delete(timer); if (!socket.destroyed) socket.write(payload.subarray(20)); }, 15); timers.add(timer);
    });
  });
  listener.listen(0, '127.0.0.1'); await once(listener, 'listening');
  const factory = createFileTransfer({ stack, messageFactory: { to: { peer: { pierceFw: token => ({ getBuff: () => Buffer.from(token, 'hex') }) } } } });
  const client = {
    search(options, callback) { callback(null, [peer('A'), peer('B')]); },
    download({ file, path: filename }, callback, stream) {
      attempts.push(file.user); const token = crypto.randomBytes(4).toString('hex');
      stack.downloadTokens[token] = { user: file.user, file: file.file, size: file.size };
      stack.download[`${file.user}_${file.file}`] = { path: filename, cb: callback, stream };
      factory('127.0.0.1', listener.address().port, token, file.user, false);
    },
  };
  try {
    const result = await downloadSong({ client, selectResult: choose, busy: new Set(), artist: 'Artist', title: 'Song', preference: '.mp3', directory: root });
    assert.deepEqual(attempts, ['A', 'B']); assert.equal(result.attempts, 2); assert.equal(path.basename(result.path), 'Artist - Song.mp3');
    assert.deepEqual(fs.readFileSync(result.path), payload); assert.deepEqual(fs.readdirSync(root), ['Artist - Song.mp3']);
    assert.equal(Object.keys(stack.download).length, 0); assert.equal(Object.keys(stack.downloadTokens).length, 0);
  } finally { for (const timer of timers) clearTimeout(timer); for (const socket of sockets) socket.destroy(); await new Promise(resolve => listener.close(resolve)); }
});
