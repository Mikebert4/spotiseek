const test = require('node:test'); const assert = require('node:assert/strict');
const fs = require('node:fs'); const path = require('node:path'); const os = require('node:os');
const { TrackSearch } = require('./fixtures/unpaced-search.cjs'); const { TransferBudget } = require('../transfer-budget'); const { downloadSong } = require('../download-session');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const source = (artist = 'Artist', file = `${artist} - Distinctive Song.mp3`) => ({ user: 'Peer', file, size: 100, slots: true, duration: 200 });
const find = (searcher, artist = 'Artist') => searcher.find({ track: { artist, title: 'Distinctive Song', durationMs: 200000 }, preference: '.mp3', context: { excludedPeers: new Set() }, busy: new Set() });

test('twenty concurrent songs all reach their artist fallback even when search-slot waiting exceeds the old deadline', async () => {
  const observed = [];
  const searcher = new TrackSearch({ search({ req, timeout }, callback) { observed.push(req); setTimeout(() => callback(null, /^artist\d+$/.test(req) ? [source(req)] : []), timeout); } },
    { concurrency: 3, scale: 0.01, maxMs: 220, maxQueueMs: 1500 });
  const results = await Promise.all(Array.from({ length: 20 }, (_, index) => find(searcher, `Artist${index}`)));
  assert.equal(results.filter(result => result.selected).length, 20);
  for (let index = 0; index < 20; index++) assert.ok(observed.includes(`artist${index}`));
  assert.equal(searcher.active, 0); assert.equal(searcher.queue.length, 0);
});

test('a candidate returned near the end of its collection window is kept after a long search-slot wait', async () => {
  const searcher = new TrackSearch({ search({ req, timeout }, cb) { setTimeout(() => cb(null, [source(req.startsWith('First') ? 'First' : 'Artist')]), timeout - 2); } },
    { concurrency: 1, maxMs: 40, maxQueueMs: 150, scale: 0.01 });
  await Promise.all([find(searcher, 'First'), find(searcher)]).then(results => assert.ok(results.every(result => result.selected)));
});

test('weak earlier results cannot crowd a later strong match out of a full candidate pool', async () => {
  let calls = 0;
  const searcher = new TrackSearch({ search(opts, cb) { calls++; cb(null, calls === 1 ? [source('Wrong One'), source('Wrong Two'), source('Wrong Three')] : [source()]); } }, { maxResults: 3, scale: 0.001 });
  assert.ok((await find(searcher)).selected); assert.equal(calls, 2);
});

test('an exhausted queue allowance is reported as an incomplete search rather than a missing song', async () => {
  const searcher = new TrackSearch({ search(opts, cb) { setTimeout(() => cb(null, [source('First')]), 35); } }, { concurrency: 1, maxMs: 100, maxQueueMs: 5 });
  const first = find(searcher, 'First');
  await assert.rejects(find(searcher), error => error.code === 'SEARCH_INCOMPLETE'); await first;
});

test('retry searches pause active transfer time without resetting time already used, while final grace remains fixed', () => {
  let now = 0; const budget = new TransferBudget({ now: () => now });
  now = 190000; budget.pauseForSearch(); now += 120000;
  assert.equal(budget.snapshot().ageMs, 190000); budget.resume(); budget.beginAttempt();
  now += 20000; budget.progress(10); assert.equal(budget.snapshot().ageMs, 210000);
  now += 29000; budget.progress(11); budget.grantFinalGrace(); const deadline = budget.graceDeadline;
  assert.equal(budget.pauseForSearch(), false); now = deadline; assert.equal(budget.snapshot().error.code, 'FINAL_WINDOW');
  now = 0; const limit = new TransferBudget({ now: () => now }); now = 239000; limit.pauseForSearch(); now += 120000; limit.resume(); limit.beginAttempt();
  now += 1000; assert.equal(limit.snapshot().error.code, 'MAX_DURATION');
});

test('a matched source gets its transfer allowance after a long initial search and after a retry search', async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-search-clock-'));
  let now = 0, searches = 0, downloads = 0;
  const searcher = { maxMs: 22000, maxQueueMs: 90000, async find() {
    searches++; now += 120000;
    return { selected: { ...source(), user: `Peer${searches}`, fileType: '.mp3' }, match: { score: 100, reason: 'Fixture' } };
  } };
  const result = await downloadSong({ client: { download({ path: filename }, callback, stream) {
    downloads++;
    if (downloads === 1) { now += 100000; callback(new Error('Peer error')); return; }
    now += 89000; fs.writeFileSync(filename, Buffer.alloc(100)); stream.push(Buffer.alloc(100)); callback(null);
  } }, searcher, busy: new Set(), artist: 'Artist', title: 'Distinctive Song', preference: '.mp3', directory,
  options: { timing: { now: () => now } } });
  assert.equal(result.status, 'downloaded'); assert.equal(result.attempts, 2); assert.equal(searches, 2);
});

test('a lost cached peer connection triggers fresh discovery instead of consuming retries on stale alternatives', async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-stale-peer-'));
  let searches = 0; const requests = [];
  const native = {
    search(opts, callback) { searches++; callback(null, (searches === 1 ? ['A', 'B'] : ['C']).map(user => ({ ...source(), user }))); },
    download({ file, path: filename }, callback, stream) {
      requests.push(file.user);
      if (file.user === 'A') { callback(new Error('User not exist')); return; }
      fs.writeFileSync(filename, Buffer.alloc(100)); stream.push(Buffer.alloc(100)); callback(null);
    },
  };
  const result = await downloadSong({ client: native, searcher: new TrackSearch(native), busy: new Set(), artist: 'Artist', title: 'Distinctive Song',
    preference: '.mp3', directory });
  assert.equal(result.status, 'downloaded'); assert.equal(result.attempts, 2); assert.equal(searches, 2); assert.deepEqual(requests, ['A', 'C']);
});

function broker() { return new SoulseekWorkerClient('dummy', 'dummy', { workerFile: path.join(__dirname, 'fixtures/phased-worker.cjs'),
  heartbeatTimeoutMs: 2000, readyTimeoutMs: 5000, searchRequestTimeoutMs: 180, requestTimeoutMs: 100, cancelTimeoutMs: 500 }); }
test('search time cannot consume the following transfer watchdog; one expired search leaves another request running', async () => {
  const client = broker();
  try {
    const expired = client.download('expire-search', 'Song', '.mp3', 'unused').catch(error => error);
    const healthy = client.download('healthy', 'Song', '.mp3', 'unused');
    assert.equal((await expired).code, 'REQUEST_TIMEOUT'); assert.equal((await healthy).status, 'downloaded');
    assert.equal(client.restarts, 0); assert.equal(client.getStatus().activeRequests, 0);
  } finally { await client.close(); }
});
test('repeated progress reports cannot renew a stage deadline indefinitely', async () => {
  const client = broker();
  try {
    await assert.rejects(client.download('expire-download', 'Song', '.mp3', 'unused'), error => error.code === 'REQUEST_TIMEOUT');
    assert.equal(client.restarts, 0); assert.equal(client.cancelling.size, 0);
  } finally { await client.close(); }
});
