const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');
const Server = require('../server');
const { ServerStatus } = require('../server-status');
const { DownloadHistory } = require('../download-history');
const { SkippedSongs } = require('../skipped-songs');
const { DownloadSettings } = require('../download-settings');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const { getDownloadDirectory } = require('../download-paths');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(check) { const deadline = Date.now() + 7000; while (!check()) { if (Date.now() > deadline) throw new Error('Condition timed out'); await delay(10); } }
const track = (artist, uri = artist) => ({ uri, artist, title: 'Song' });
async function fixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-songs-test-'));
  const history = new DownloadHistory(path.join(root, 'history.json'));
  const skips = new SkippedSongs(path.join(root, 'skips.json'));
  const settings = new DownloadSettings(path.join(root, 'settings.json'));
  settings.set(root);
  const status = new ServerStatus();
  const client = new SoulseekWorkerClient('dummy', 'dummy', { workerFile: path.join(__dirname, 'fixtures', 'fake-song-worker.cjs'), maxConcurrent: 1, restartDelayMs: 20, readyTimeoutMs: 6000, heartbeatTimeoutMs: 3000, requestTimeoutMs: 10000 });
  const app = new Server({ status, soulseekClient: client, downloadHistory: history, skippedSongs: skips, downloadSettings: settings });
  const listener = app.serveExpress(0); await once(listener, 'listening');
  const base = `http://127.0.0.1:${listener.address().port}`;
  const call = async (route, method = 'GET', body, origin) => {
    const response = await fetch(base + route, { method, headers: { 'Content-Type': 'application/json', ...(origin ? { Origin: origin } : {}) }, ...(body ? { body: JSON.stringify(body) } : {}) });
    return { code: response.status, data: await response.json() };
  };
  const start = async (id, tracks, existingAction = 'copy') => {
    const response = await call('/download', 'POST', { playlistId: id, playlistName: id, tracks, fileTypePreference: '.mp3', existingAction, parallelDownloads: 1 });
    assert.equal(response.code, 200);
    return status.jobs.find(job => job.id === response.data.job.id);
  };
  return { root, history, skips, settings, client, status, call, start, directory: id => getDownloadDirectory(id, id, settings.data.parentFolder),
    close: async () => { await client.close(); await new Promise(resolve => listener.close(resolve)); } };
}

test('skips persist across restarts; unskip persists without touching any downloaded file', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-skip-store-'));
  const filename = path.join(root, 'skips.json'); const song = track('Artist');
  let store = new SkippedSongs(filename);
  store.set({ ...song, skipped: true });
  store = new SkippedSongs(filename); assert.equal(store.has(song.uri), true);
  const revision = store.snapshot().revision;
  store.set({ ...song, skipped: true }); assert.equal(store.snapshot().revision, revision);
  store.set({ ...song, skipped: false });
  assert.equal(new SkippedSongs(filename).has(song.uri), false);
  assert.throws(() => store.set({ ...song, skipped: 'yes' }), /skip choice/);
});

test('skipping the active song stops its worker transfer, cleans its partial, and continues the batch', async () => {
  const f = await fixture();
  try {
    const job = await f.start('A', [track('Complete'), track('Hold'), track('Next')]);
    await until(() => job.tracks[1].percent === 42);
    assert.equal(job.tracks[0].state, 'complete');
    const original = fs.readFileSync(path.join(f.directory('A'), 'Complete - Song.mp3'));
    const response = await f.call('/skips', 'PUT', { ...track('Hold'), skipped: true });
    assert.equal(response.code, 200);
    await until(() => job.state === 'completed');
    assert.deepEqual(job.tracks.map(row => row.state), ['complete', 'skipped', 'complete']);
    assert.equal(job.omitted, 1); assert.equal(job.failed, 0); assert.equal(job.downloaded, 2);
    assert.deepEqual(fs.readFileSync(path.join(f.directory('A'), 'Complete - Song.mp3')), original);
    assert.equal(fs.readdirSync(f.directory('A')).some(name => name.endsWith('.partial')), false);
    assert.equal(f.history.data.tracks['Hold|.mp3'], undefined);
    const next = await f.start('B', [track('Hold')]); await until(() => next.state === 'completed');
    assert.equal(next.tracks[0].state, 'skipped');
    await f.call('/skips', 'PUT', { ...track('Hold'), skipped: false });
    const retried = await f.start('B', [track('Complete', 'Hold')]); await until(() => retried.state === 'completed');
    assert.equal(retried.tracks[0].state, 'complete');
  } finally { await f.close(); }
});

test('skipping a queued song does not interrupt another transfer; unskip before its turn includes it', async () => {
  const f = await fixture();
  try {
    const first = await f.start('A', [track('Hold')]); await until(() => first.tracks[0].percent === 42);
    const thread = f.client.worker.threadId;
    const next = await f.start('B', [track('Next')]);
    await f.call('/skips', 'PUT', { ...track('Next'), skipped: true });
    assert.equal(f.client.worker.threadId, thread);
    await until(() => next.state === 'completed'); assert.equal(next.omitted, 1);
    const pending = track('After');
    await f.call('/skips', 'PUT', { ...pending, skipped: true });
    const third = await f.start('C', [track('Other'), pending]);
    await f.call('/skips', 'PUT', { ...pending, skipped: false });
    await f.call(`/jobs/${first.id}/cancel`, 'POST');
    await until(() => third.state === 'completed');
    assert.equal(third.tracks[1].state, 'complete');
  } finally { await f.close(); }
});

test('preview performs no downloads or copies; policies copy by default, skip, or download again', async () => {
  const f = await fixture();
  try {
    const original = await f.start('A', [track('Original', 'shared')]); await until(() => original.state === 'completed');
    const song = track('New transfer', 'shared');
    const preview = await f.call('/playlist/preview', 'POST', { tracks: [song], playlistId: 'B', playlistName: 'B', fileTypePreference: '.mp3' });
    assert.equal(preview.data.rows[0].state, 'local_available'); assert.equal(fs.existsSync(f.directory('B')), false);
    const copy = await f.start('B', [song]); await until(() => copy.state === 'completed'); assert.equal(copy.tracks[0].state, 'copied');
    assert.deepEqual(fs.readdirSync(f.directory('B')), ['Original - Song.mp3']);
    const skipped = await f.start('C', [song], 'skip'); await until(() => skipped.state === 'completed');
    assert.equal(skipped.tracks[0].state, 'exists_elsewhere'); assert.deepEqual(fs.readdirSync(f.directory('C')), []);
    assert.equal(f.skips.has(song.uri), false);
    const again = await f.start('D', [song], 'download'); await until(() => again.state === 'completed');
    assert.equal(again.downloaded, 1); assert.deepEqual(fs.readdirSync(f.directory('D')), ['New transfer - Song.mp3']);
    const here = await f.start('B', [song], 'download'); await until(() => here.state === 'completed'); assert.equal(here.tracks[0].state, 'exists');
    fs.unlinkSync(path.join(f.directory('A'), 'Original - Song.mp3'));
    fs.unlinkSync(path.join(f.directory('B'), 'Original - Song.mp3'));
    fs.unlinkSync(path.join(f.directory('D'), 'New transfer - Song.mp3'));
    const missing = await f.call('/playlist/preview', 'POST', { tracks: [song], playlistId: 'E', playlistName: 'E', fileTypePreference: '.mp3', existingAction: 'skip' });
    assert.equal(missing.data.rows[0].state, 'ready');
  } finally { await f.close(); }
});

test('not found is distinguished from failure, progress reaches 100 only for verified completion', async () => {
  const f = await fixture();
  try {
    const job = await f.start('A', [track('Not found'), track('Hold')]);
    await until(() => job.tracks[1].percent === 42);
    assert.equal(job.tracks[0].state, 'not_found'); assert.equal(job.tracks[0].percent, null);
    const snapshot = (await f.call('/status')).data;
    assert.equal(snapshot.jobs[0].tracks[1].receivedBytes, 42); assert.equal(snapshot.jobs[0].tracks[1].totalBytes, 100);
    await f.call(`/jobs/${job.id}/cancel`, 'POST'); await until(() => job.state === 'cancelled');
    assert.equal(job.tracks[1].state, 'cancelled');
  } finally { await f.close(); }
});

test('download folder settings survive restart and only new batches use the new destination', async () => {
  const f = await fixture();
  try {
    const first = await f.start('A', [track('Hold'), track('Next')]); await until(() => first.tracks[0].percent === 42);
    const originalDirectory = first.directory;
    const nextRoot = path.join(f.root, 'New parent'); fs.mkdirSync(nextRoot);
    assert.equal((await f.call('/settings', 'PUT', { parentFolder: nextRoot })).code, 200);
    assert.equal(new DownloadSettings(f.settings.filename).data.parentFolder, nextRoot);
    assert.equal(first.directory, originalDirectory);
    await f.call('/skips', 'PUT', { ...track('Hold'), skipped: true }); await until(() => first.state === 'completed');
    assert.equal(fs.existsSync(path.join(originalDirectory, 'Next - Song.mp3')), true);
    const next = await f.start('__liked_songs__', [track('New')]); await until(() => next.state === 'completed');
    assert.equal(next.directory, path.join(nextRoot, 'Spotify Liked'));
    assert.equal((await f.call('/settings', 'PUT', { parentFolder: 'relative' })).code, 400);
  } finally { await f.close(); }
});

test('invalid requests, unrelated websites and duplicate batches cannot change choices or start extra work', async () => {
  const f = await fixture();
  try {
    assert.equal((await f.call('/skips', 'PUT', { ...track('A'), skipped: true }, 'https://example.com')).code, 403);
    assert.equal(f.skips.has('A'), false);
    assert.equal((await f.call('/skips', 'PUT', { uri: 'A', skipped: true })).code, 400);
    assert.equal((await f.call('/settings', 'PUT', { parentFolder: f.root }, 'https://example.com')).code, 403);
    assert.equal((await f.call('/settings', 'PUT', { parentFolder: f.root }, 'http://127.0.0.1:3001')).code, 403);
    const job = await f.start('A', [track('Hold')]); await until(() => job.tracks[0].percent === 42);
    const duplicate = await f.call('/download', 'POST', { playlistId: 'A', playlistName: 'A', tracks: [track('Other')] });
    assert.equal(duplicate.code, 409); assert.equal(f.status.jobs.length, 1);
    await f.call(`/jobs/${job.id}/cancel`, 'POST');
  } finally { await f.close(); }
});

test('a failed skip save does not stop the transfer or silently remember an unsaved choice', async () => {
  const f = await fixture();
  try {
    const job = await f.start('A', [track('Hold')]); await until(() => job.tracks[0].percent === 42);
    const thread = f.client.worker.threadId;
    const blocked = path.join(f.root, 'is-a-directory'); fs.mkdirSync(blocked); f.skips.filename = blocked;
    assert.equal((await f.call('/skips', 'PUT', { ...track('Hold'), skipped: true })).code, 500);
    assert.equal(f.skips.has('Hold'), false); assert.equal(f.client.worker.threadId, thread); assert.equal(job.tracks[0].state, 'downloading');
    await f.call(`/jobs/${job.id}/cancel`, 'POST');
  } finally { await f.close(); }
});

test('remembered skipping applies to both an active song and another batch waiting on its history lock', async () => {
  const f = await fixture();
  try {
    const first = await f.start('A', [track('Hold', 'shared')]); await until(() => first.tracks[0].percent === 42);
    const second = await f.start('B', [track('Other', 'shared')]);
    assert.equal((await f.call('/skips', 'PUT', { ...track('Hold', 'shared'), skipped: true })).code, 200);
    await until(() => first.state === 'completed' && second.state === 'completed');
    assert.equal(first.omitted, 1); assert.equal(second.omitted, 1);
    assert.deepEqual(fs.readdirSync(f.directory('A')), []); assert.deepEqual(fs.readdirSync(f.directory('B')), []);
  } finally { await f.close(); }
});

test('a previously unrecorded destination song previews as Exists and completes without a worker request', async () => {
  const f = await fixture();
  try {
    const directory = f.directory('A'); fs.mkdirSync(directory, { recursive: true });
    const filename = path.join(directory, 'Hold - Song.mp3'); fs.writeFileSync(filename, 'keep this local encoding');
    const preview = await f.call('/playlist/preview', 'POST', { tracks: [track('Hold')], playlistId: 'A', playlistName: 'A', fileTypePreference: '.mp3' });
    assert.equal(preview.data.rows[0].state, 'exists'); assert.equal(preview.data.rows[0].percent, 100);
    const job = await f.start('A', [track('Hold')], 'download'); await until(() => job.state === 'completed');
    assert.equal(job.failed, 0); assert.equal(job.skipped, 1); assert.equal(job.tracks[0].state, 'exists');
    assert.equal(job.tracks[0].percent, 100); assert.equal(f.client.requestId, 0);
    assert.equal(fs.readFileSync(filename, 'utf8'), 'keep this local encoding');
  } finally { await f.close(); }
});


test('the bundled worker does not expose the old browser routes or authorize browser requests', async () => {
  const f = await fixture();
  try {
    for (const route of ['/', '/login', '/callback', '/tracker']) {
      assert.equal((await f.call(route)).code, 404);
    }
    assert.equal((await f.call('/settings/browse', 'POST')).code, 404);
    assert.equal((await f.call('/status', 'GET', undefined, 'http://127.0.0.1:3000')).code, 403);
    assert.equal((await f.call('/status')).code, 200);
  } finally { await f.close(); }
});

test('the bundled worker requires its private pipe unless opening an ephemeral fixture', () => {
  const server = new Server({ soulseekClient: { close: async () => {} }, downloadHistory: {} });
  assert.throws(() => server.serveExpress(), /private worker pipe/);
  assert.throws(() => server.serveExpress(8888), /private worker pipe/);
});
