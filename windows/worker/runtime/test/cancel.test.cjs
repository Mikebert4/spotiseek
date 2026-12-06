const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');
const Server = require('../server');
const { ServerStatus } = require('../server-status');
const { DownloadHistory } = require('../download-history');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const fixtureFile = path.join(__dirname, 'fixtures', 'fake-cancel-worker.cjs');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(check, ms = 6000) { const end = Date.now() + ms; while (!check()) { if (Date.now() > end) throw new Error('condition timed out'); await delay(10); } }
const makeBroker = options => new SoulseekWorkerClient('dummy', 'dummy', { workerFile: fixtureFile, maxConcurrent: 1, heartbeatTimeoutMs: 1500, restartDelayMs: 20, readyTimeoutMs: 5000, requestTimeoutMs: 5000, ...options });

async function fixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-cancel-test-'));
  const history = new DownloadHistory(path.join(root, 'history.json'));
  const status = new ServerStatus();
  const client = makeBroker();
  const app = new Server({ status, soulseekClient: client, downloadHistory: history, downloadDirectoryFor: id => path.join(root, id) });
  const listener = app.serveExpress(0);
  await once(listener, 'listening');
  const base = `http://127.0.0.1:${listener.address().port}`;
  const track = (artist, uri = artist) => ({ artist, uri, title: 'Song' });
  const start = async (id, tracks) => {
    const response = await fetch(base + '/download', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ playlistId: id, playlistName: id, tracks, fileTypePreference: '.mp3' }) });
    assert.equal(response.status, 200); await response.text();
    return status.jobs.find(job => job.playlistName === id);
  };
  const cancel = (job, origin) => fetch(base + `/jobs/${job.id}/cancel`, { method: 'POST', headers: origin ? { Origin: origin } : {} });
  return { root, history, status, client, app, listener, base, track, start, cancel,
    close: async () => { await client.close(); await new Promise(resolve => listener.close(resolve)); } };
}

test('cancelling a real worker transfer stops the batch and keeps completed files/history', async () => {
  const f = await fixture();
  try {
    const job = await f.start('A', [f.track('Complete'), f.track('hold'), f.track('Never')]);
    await until(() => [...f.client.pending.values()].some(request => request.temporary));
    const complete = path.join(f.root, 'A', 'Complete - Song.mp3');
    const bytes = fs.readFileSync(complete);
    const browser = await f.cancel(job, 'http://127.0.0.1:3000');
    assert.equal(browser.status, 403); await browser.json();
    assert.equal(job.state, 'running');
    const response = await f.cancel(job);
    assert.equal(response.status, 200); await response.json();
    await until(() => job.state === 'cancelled');
    assert.equal(job.processed, 1); assert.equal(job.downloaded, 1); assert.equal(job.failed, 0); assert.equal(job.cancelled, 2);
    assert.deepEqual(fs.readFileSync(complete), bytes);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'A')), ['Complete - Song.mp3']);
    assert.ok(f.history.data.tracks['Complete|.mp3']);
    assert.equal(f.history.data.tracks['hold|.mp3'], undefined);
    assert.equal(f.client.restarts, 0);
    assert.equal((await fetch(f.base + '/status')).status, 200);
    assert.equal((await f.cancel(job)).status, 200);
    const next = await f.start('After', [f.track('Next')]);
    await until(() => next.state === 'completed');
    assert.equal(next.downloaded, 1);
  } finally { await f.close(); }
});

test('cancelling a queued batch does not interrupt another batch or start its queued track', async () => {
  const f = await fixture();
  try {
    const first = await f.start('First', [f.track('hold')]);
    await until(() => [...f.client.pending.values()].some(request => request.temporary));
    const threadId = f.client.worker.threadId;
    const queued = await f.start('Queued', [f.track('Never')]);
    assert.equal((await f.cancel(queued)).status, 200);
    await until(() => queued.state === 'cancelled');
    assert.equal(first.state, 'running');
    assert.equal(f.client.worker.threadId, threadId);
    assert.equal(f.client.pending.size, 1);
    await f.cancel(first); await f.client.waitReady();
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'Queued')), []);
    assert.equal(f.history.data.tracks['Never|.mp3'], undefined);
  } finally { await f.close(); }
});

test('a cancelled batch waiting on another batch\'s history lock never downloads later', async () => {
  const f = await fixture();
  try {
    const first = await f.start('First', [f.track('hold', 'shared')]);
    await until(() => [...f.client.pending.values()].some(request => request.temporary));
    const queued = await f.start('Queued', [f.track('Never', 'shared')]);
    await f.cancel(queued); await until(() => queued.state === 'cancelled');
    await f.cancel(first); await f.client.waitReady(); await delay(50);
    assert.equal(queued.processed, 0);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'Queued')), []);
  } finally { await f.close(); }
});

test('cancel rejects unknown/finished batches and requests from unrelated websites', async () => {
  const f = await fixture();
  try {
    const active = await f.start('Active', [f.track('hold')]);
    await until(() => f.client.pending.size > 0);
    assert.equal((await f.cancel(active, 'https://example.com')).status, 403);
    assert.equal(active.state, 'running');
    assert.equal((await fetch(f.base + '/jobs/missing/cancel', { method: 'POST' })).status, 404);
    await f.cancel(active);
    const finished = await f.start('Finished', [f.track('Done')]);
    await until(() => finished.state === 'completed');
    assert.equal((await f.cancel(finished)).status, 409);
    assert.equal(finished.state, 'completed');
  } finally { await f.close(); }
});

test('cancelling while waiting for a connection clears listeners and does not start a request', async () => {
  const client = makeBroker({ workerData: { delayReady: 800 } });
  const controller = new AbortController();
  try {
    const result = client.downloadWithSignal(controller.signal, 'Never', 'Song', '.mp3', 'unused');
    await delay(30); controller.abort();
    await assert.rejects(result, { code: 'CANCELLED' });
    await until(() => client.listenerCount('state') === 0);
    assert.equal(client.pending.size, 0);
    assert.equal(client.restarts, 0);
  } finally { await client.close(); }
});

test('cancelling during recovery prevents the automatic retry of that batch', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-cancel-recovery-'));
  const client = makeBroker({ heartbeatTimeoutMs: 600, restartDelayMs: 100, workerData: { marker: path.join(root, 'once') } });
  const controller = new AbortController();
  try {
    const result = client.downloadWithSignal(controller.signal, 'recover', 'Song', '.mp3', root);
    const caught = result.catch(error => error);
    await until(() => client.state === 'restarting');
    controller.abort();
    assert.equal((await caught).code, 'CANCELLED');
    await client.waitReady(); await delay(50);
    assert.equal(fs.existsSync(path.join(root, 'recover - Song.mp3')), false);
    assert.equal(client.pending.size, 0);
  } finally { await client.close(); }
});

test('the real worker registers its temporary file before transfer and removes it on cancellation', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-cancel-handshake-'));
  const client = makeBroker({ workerFile: path.join(__dirname, 'fixtures', 'fake-handshake-worker.cjs'), heartbeatTimeoutMs: 3000 });
  const controller = new AbortController();
  try {
    const result = client.downloadWithSignal(controller.signal, 'hold', 'Song', '.mp3', root);
    const caught = result.catch(error => error);
    await until(() => [...client.pending.values()].some(request => request.temporary && fs.existsSync(request.temporary)));
    controller.abort();
    assert.equal((await caught).code, 'CANCELLED');
    await client.waitForCancellation(controller.signal);
    assert.deepEqual(fs.readdirSync(root), []);
    assert.equal(client.restarts, 0);
  } finally { await client.close(); }
});
