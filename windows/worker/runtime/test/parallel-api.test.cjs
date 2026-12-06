const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');
const Server = require('../server');
const { ServerStatus } = require('../server-status');
const { DownloadSettings } = require('../download-settings');
const { DownloadHistory } = require('../download-history');
const { SkippedSongs } = require('../skipped-songs');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(condition) { const end = Date.now() + 8000; while (!condition()) { if (Date.now() > end) throw new Error('Condition timed out'); await delay(5); } }
const track = (artist, uri = artist) => ({ uri, artist, title: 'Song' });
async function fixture({ initialMs = 80 } = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-parallel-api-'));
  const status = new ServerStatus();
  const settings = new DownloadSettings(path.join(root, 'settings.json')); settings.set(root);
  const client = new SoulseekWorkerClient('dummy', 'dummy', { workerFile: path.join(__dirname, 'fixtures/parallel-song-worker.cjs'), restartDelayMs: 20,
    workerData: { timing: { initialMs, maxMs: 800, idleMs: 30, graceMs: 100 } } });
  const app = new Server({ status, soulseekClient: client, downloadSettings: settings, skippedSongs: new SkippedSongs(path.join(root, 'skips.json')),
    downloadHistory: new DownloadHistory(path.join(root, 'history.json')), downloadDirectoryFor: id => path.join(root, id) });
  const listener = app.serveExpress(0); await once(listener, 'listening');
  const call = async (route, method = 'GET', body) => {
    const response = await fetch(`http://127.0.0.1:${listener.address().port}${route}`, { method, headers: { 'Content-Type': 'application/json' }, ...(body ? { body: JSON.stringify(body) } : {}) });
    return { status: response.status, data: await response.json() };
  };
  const start = async (tracks, parallelDownloads = 2) => {
    const response = await call('/download', 'POST', { tracks, parallelDownloads, playlistId: 'A', playlistName: 'A', fileTypePreference: '.mp3' });
    assert.equal(response.status, 200); return status.jobs.find(job => job.id === response.data.job.id);
  };
  await client.waitReady();
  return { root, status, settings, client, call, start, close: async () => { await client.close(); await new Promise(resolve => listener.close(resolve)); } };
}

test('API runs ten songs concurrently by default, attributes out-of-order outcomes to the correct rows, and preserves the setting', async () => {
  const f = await fixture();
  try {
    const response = await f.call('/download', 'POST', { tracks: Array.from({ length: 12 }, (_, i) => track(`track${i}-140`)), playlistId: 'A', playlistName: 'A', fileTypePreference: '.mp3' });
    assert.equal(response.status, 200); const job = f.status.jobs.find(item => item.id === response.data.job.id);
    await until(() => f.client.pending.size === 10);
    assert.equal(job.parallelDownloads, 10); assert.equal(job.activeTrackIds.length, 10);
    await until(() => job.state === 'completed'); assert.equal(job.downloaded, 12); assert.equal(job.failed, 0);
    assert.ok(job.tracks.every(row => row.state === 'complete' && row.percent === 100));
    const saved = await f.call('/settings', 'PUT', { parallelDownloads: 3 }); assert.equal(saved.data.parallelDownloads, 3);
    assert.equal(new DownloadSettings(f.settings.filename).data.parallelDownloads, 3);
    assert.equal((await f.call('/settings', 'PUT', { parallelDownloads: 100 })).status, 400);
  } finally { await f.close(); }
});

test('the API adjusts admission to the shared search backlog and respects a smaller user limit', async () => {
  const f = await fixture({ initialMs: 400 });
  const readStatus = f.client.getStatus.bind(f.client);
  let queued = 12;
  f.client.getStatus = () => ({ ...readStatus(), searches: { queued } });
  try {
    const job = await f.start(Array.from({ length: 44 }, (_, i) => track(`pressure${i}-260`)), 20);
    await until(() => f.client.pending.size === 8);
    assert.equal(job.parallelDownloads, 8);
    queued = 6;
    await until(() => job.parallelDownloads === 10 && f.client.pending.size === 10);
    queued = 5;
    await until(() => job.parallelDownloads === 20 && f.client.pending.size === 20);
    await until(() => job.state === 'completed');
    assert.equal(job.downloaded, 44);
    assert.equal(job.failed, 0);

    queued = 12;
    const smaller = await f.start([track('small-first-100'), track('small-second-100')], 1);
    assert.equal(smaller.parallelDownloads, 1);
    await until(() => smaller.state === 'completed');
    assert.equal(smaller.downloaded, 2);
  } finally { await f.close(); }
});

test('a progressing extended transfer continues beside later songs and receives one final finishing window', async () => {
  const f = await fixture();
  try {
    const job = await f.start([track('slow-280'), ...Array.from({ length: 4 }, (_, i) => track(`fast${i}-55`))]);
    await until(() => job.processed >= 2);
    assert.equal(job.tracks[0].state, 'downloading'); assert.equal(job.tracks[0].extended, true);
    assert.ok(job.tracks.slice(1).some(row => row.state === 'complete'));
    await until(() => job.state === 'completed'); assert.ok(job.finishingAt); assert.equal(job.failed, 0); assert.equal(job.downloaded, 5);
    assert.equal(f.status.logs.filter(entry => entry.message.includes('only progressing extended')).length, 1);
  } finally { await f.close(); }
});

test('skip stops only the chosen parallel transfer, remembers it, and does not reconnect the other transfer', async () => {
  const f = await fixture();
  try {
    const job = await f.start([track('held'), track('slow-150')]);
    await until(() => job.tracks.every(row => row.receivedBytes > 0)); const thread = f.client.worker.threadId;
    assert.equal((await f.call('/skips', 'PUT', { ...track('held'), skipped: true })).status, 200);
    assert.equal(f.client.worker.threadId, thread); assert.equal(f.client.restarts, 0);
    await until(() => job.state === 'completed'); assert.deepEqual(job.tracks.map(row => row.state), ['skipped', 'complete']);
    assert.equal(job.omitted, 1); assert.equal(job.downloaded, 1); assert.equal(job.failed, 0);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'A')), ['slow-150 - Song.mp3']);
  } finally { await f.close(); }
});

test('cancel stops every active transfer in a parallel batch, leaves queued songs untouched, and keeps finished files', async () => {
  const f = await fixture();
  try {
    const job = await f.start([track('first-20'), track('heldA'), track('heldB'), track('heldC'), track('queuedD'), track('queuedE')], 3);
    await until(() => job.processed === 1 && f.client.pending.size === 3);
    assert.equal((await f.call(`/jobs/${job.id}/cancel`, 'POST')).status, 200);
    await until(() => job.state === 'cancelled');
    assert.equal(job.processed, 1); assert.equal(job.cancelled, 5); assert.equal(f.client.pending.size, 0); assert.equal(f.client.cancelling.size, 0);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'A')), ['first-20 - Song.mp3']);
    assert.equal(job.tracks[0].state, 'complete'); assert.ok(job.tracks.slice(1).every(row => row.state === 'cancelled'));
  } finally { await f.close(); }
});

test('stalled transfers fail without receiving final grace while healthy transfers complete', async () => {
  const f = await fixture();
  try {
    const job = await f.start([track('stalled'), track('slow-150')]); await until(() => job.state === 'completed');
    assert.equal(job.tracks[0].state, 'failed'); assert.match(job.tracks[0].message, /stopped making progress/);
    assert.equal(job.tracks[0].finishing, false); assert.equal(job.tracks[1].state, 'complete'); assert.equal(job.failed, 1);
  } finally { await f.close(); }
});
