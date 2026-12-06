const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { TrackSearch } = require('../track-search');
const { SearchPacer } = require('../search-pacer');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const Message = require('slsk-client/lib/message');
const { restriction } = require('../soulseek-server-signals');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const source = req => ({ user: 'Fixture peer', file: `${req}.mp3`, size: 100, slots: true, duration: 200 });
const find = (searcher, artist, signal) => searcher.find({ track: { artist, title: 'Distinctive Song', durationMs: 200000 }, preference: '.mp3', busy: new Set(), context: { excludedPeers: new Set() }, signal });

test('twenty songs share pacing and retain a match after deliberate waiting exceeds their former queue allowance', async () => {
  const starts = []; let active = 0, peak = 0;
  const searcher = new TrackSearch({ search({ req }, done) {
    starts.push(Date.now()); active++; peak = Math.max(peak, active);
    setTimeout(() => { active--; done(null, [source(req)]); }, 95);
  } }, { pacer: new SearchPacer({ intervalMs: 15 }), maxQueueMs: 5, maxMs: 200 });
  const songs = await Promise.all(Array.from({ length: 20 }, (_, i) => find(searcher, `Artist${i}`)));
  assert.equal(songs.filter(song => song.selected).length, 20);
  for (let i = 1; i < starts.length; i++) assert.ok(starts[i] - starts[i - 1] >= 15);
  assert.equal(peak, 6); assert.equal(searcher.queue.length, 0);
});

test('identical inflight searches and cache hits do not spend another network allowance', async () => {
  let calls = 0;
  const searcher = new TrackSearch({ search(opts, cb) { calls++; setTimeout(() => cb(null, [source('Artist Distinctive Song')]), 5); } }, { pacer: new SearchPacer({ intervalMs: 30 }) });
  await Promise.all([searcher.search('same', 20), searcher.search('same', 20)]);
  const reserved = searcher.pacer.nextStartAt;
  assert.equal((await searcher.search('same', 20)).cacheHit, true);
  assert.equal(calls, 1); assert.equal(searcher.pacer.nextStartAt, reserved);
  await searcher.search('different', 20); assert.equal(calls, 2);
});

test('independent title and album queries still require the Spotify artist and version to match', async () => {
  for (const stage of ['title', 'album']) {
    const requests = [];
    const searcher = new TrackSearch({ search({ req }, cb) {
      requests.push(req);
      cb(null, req === (stage === 'title' ? 'distinctive song' : 'distinctive album')
        ? [source('WrongArtist Distinctive Song'), source('Artist Distinctive Song (Live)'), source('Artist Distinctive Song')] : []);
    } }, { pacer: new SearchPacer({ intervalMs: 5 }) });
    const result = await searcher.find({ track: { artist: 'Artist', title: 'Distinctive Song', album: 'Distinctive Album', durationMs: 200000 }, preference: '.mp3', busy: new Set(), context: { excludedPeers: new Set() } });
    assert.equal(result.selected.file, 'Artist Distinctive Song.mp3');
    assert.ok(requests.includes(stage === 'title' ? 'distinctive song' : 'distinctive album'));
  }
});

test('cancelling a paced song is immediate and never sends its abandoned query', async () => {
  const queries = [];
  const searcher = new TrackSearch({ search({ req }, cb) { queries.push(req); cb(null, [source(req)]); } }, { pacer: new SearchPacer({ intervalMs: 40 }) });
  await find(searcher, 'First');
  const controller = new AbortController(); const cancelled = find(searcher, 'CancelledArtist', controller.signal); controller.abort();
  await assert.rejects(cancelled, error => error.code === 'CANCELLED');
  await find(searcher, 'Last'); assert.equal(queries.length, 2); assert.ok(queries.every(query => !query.includes('CancelledArtist')));
});

test('pacing and explicit cooldown survive restarts; unreadable state fails closed', () => {
  const filename = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-pacer-')), 'policy.json');
  let now = 100000;
  let pacer = new SearchPacer({ filename, now: () => now });
  assert.equal(pacer.intervalMs, 8000);
  now += 8000; assert.equal(pacer.reserve(), true);
  now += 7999; assert.equal(pacer.reserve(), false);
  now += 1; assert.equal(pacer.reserve(), true);
  pacer = new SearchPacer({ filename, now: () => now }); assert.equal(pacer.reserve(), false);
  pacer.pause(now + 1800000, 'Fixture restriction');
  pacer = new SearchPacer({ filename, now: () => now });
  assert.equal(pacer.snapshot().pausedUntil, now + 1800000); assert.equal(pacer.reserve(), false);
  now += 1800000; assert.equal(pacer.reserve(), true);
  fs.writeFileSync(filename, '{}'); assert.throws(() => new SearchPacer({ filename }), /unreadable/);
});

test('a final finishing deadline still bounds waiting and cannot be renewed by pacing', async () => {
  const searcher = new TrackSearch({ search() { assert.fail('A query was sent during a pause'); } }, { pacer: new SearchPacer({ intervalMs: 40 }) });
  searcher.pacer.pause(Date.now() + 1000, 'Fixture pause');
  await assert.rejects(searcher.find({ track: { artist: 'Artist', title: 'Song' }, preference: '.mp3', busy: new Set(), context: { excludedPeers: new Set() }, maxMs: 20 }), error => error.code === 'SEARCH_INCOMPLETE');
  await delay(25); searcher.drain(); assert.equal(searcher.queue.length, 0);
});

test('live pacing updates suspend the broker search clock, but a stranded queue still times out', async () => {
  const client = new SoulseekWorkerClient('fixture', 'fixture', { workerFile: path.join(__dirname, 'fixtures/pacing-worker.cjs'), searchRequestTimeoutMs: 120,
    requestTimeoutMs: 200, searchQueueHeartbeatMs: 100, heartbeatTimeoutMs: 2000, cancelTimeoutMs: 500 });
  try {
    const stranded = client.download('stranded', 'Song', '.mp3', 'unused').catch(error => error);
    const live = client.download('live', 'Song', '.mp3', 'unused');
    assert.equal((await stranded).code, 'REQUEST_TIMEOUT');
    assert.equal((await live).status, 'downloaded'); assert.equal(client.restarts, 0);
  } finally { await client.close(); }
});

test('an explicit network pause prevents reconnecting until its deadline while the request waits', async () => {
  const marker = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-cooldown-')), 'attempts.json');
  const client = new SoulseekWorkerClient('fixture', 'fixture', { workerFile: path.join(__dirname, 'fixtures/pacing-worker.cjs'), workerData: { marker },
    searchRequestTimeoutMs: 120, requestTimeoutMs: 200, searchQueueHeartbeatMs: 100, readyTimeoutMs: 500, heartbeatTimeoutMs: 2000, restartDelayMs: 10 });
  try {
    assert.equal((await client.download('cooldown', 'Song', '.mp3', 'unused')).status, 'downloaded');
    const attempts = JSON.parse(fs.readFileSync(marker)); assert.equal(attempts.length, 2); assert.ok(attempts[1] - attempts[0] >= 180); assert.equal(client.restarts, 1);
  } finally { await client.close(); }
});

test('only a current server restriction activates a cooldown; another user or stale notice cannot extend it', () => {
  const now = 2000000;
  const message = (user, timestamp) => {
    const body = new Message().int32(22).int32(1).int32(timestamp).str(user).str('System Message: You have been banned for 30 minutes.').int8(1).getBuff();
    return new Message(body);
  };
  assert.equal(restriction(message('server', now / 1000), now).until, now + 1800000);
  assert.equal(restriction(message('Other user', now / 1000), now), null);
  assert.ok(restriction(message('server', 1), now).until < now);
});

test('consecutive unsuccessful logins increase the reconnection backoff and a ready connection clears it', async () => {
  const marker = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-backoff-')), 'attempts.json');
  const client = new SoulseekWorkerClient('fixture', 'fixture', { workerFile: path.join(__dirname, 'fixtures/pacing-worker.cjs'), workerData: { backoffMarker: marker },
    searchRequestTimeoutMs: 120, requestTimeoutMs: 200, searchQueueHeartbeatMs: 100, readyTimeoutMs: 1000, heartbeatTimeoutMs: 2000, restartDelayMs: 10 });
  try {
    assert.equal((await client.download('live', 'Song', '.mp3', 'unused')).status, 'downloaded');
    assert.deepEqual(JSON.parse(fs.readFileSync(marker)), [30000, 60000, 120000]); assert.equal(client.connectionFailures, 0); assert.equal(client.restarts, 2);
  } finally { await client.close(); }
});

test('a fresh search after a disconnected peer uses the same paced allowance', async () => {
  const { downloadSong } = require('../download-session');
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-paced-retry-'));
  const starts = []; const peers = [];
  const native = { search({ req }, cb) { starts.push(Date.now()); cb(null, [{ ...source(req), user: starts.length === 1 ? 'A' : 'B' }]); },
    download({ file, path: filename }, cb, stream) { peers.push(file.user); if (file.user === 'A') { cb(new Error('User not exist')); return; } fs.writeFileSync(filename, Buffer.alloc(100)); stream.push(Buffer.alloc(100)); cb(null); } };
  const result = await downloadSong({ client: native, searcher: new TrackSearch(native, { pacer: new SearchPacer({ intervalMs: 25 }) }), busy: new Set(),
    artist: 'Artist', title: 'Distinctive Song', preference: '.mp3', directory });
  assert.equal(result.status, 'downloaded'); assert.deepEqual(peers, ['A', 'B']); assert.equal(starts.length, 2); assert.ok(starts[1] - starts[0] >= 25);
});

test('the server adapter recognises fragmented restriction messages and acknowledges only the notice', async () => {
  const { EventEmitter } = require('node:events');
  const filename = require.resolve('slsk-client/lib/server'); const original = require(filename);
  class FakeServer { constructor() { this.conn = new EventEmitter(); this.conn.destroyed = false; this.acks = []; this.conn.write = bytes => this.acks.push(bytes); } }
  require.cache[filename].exports = FakeServer;
  try {
    const signals = require('../soulseek-server-signals').installServerSignals();
    const observed = []; signals.on('restriction', signal => observed.push(signal));
    const Server = require(filename); const server = new Server();
    const data = new Message().int32(22).int32(7).int32(Math.floor(Date.now() / 1000)).str('server').str('System Message: You have been banned for 30 minutes.').int8(1).getBuff();
    server.conn.emit('data', data.subarray(0, 3)); server.conn.emit('data', data.subarray(3));
    await delay(5);
    assert.equal(observed.length, 1); assert.ok(observed[0].until > Date.now() + 1790000);
    assert.equal(server.acks.length, 1); assert.equal(server.acks[0].readUInt32LE(4), 23); assert.equal(server.acks[0].readUInt32LE(8), 7);
    server.conn.emit('close');
  } finally { require.cache[filename].exports = original; }
});
