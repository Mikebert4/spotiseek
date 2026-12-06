const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');
const Server = require('../server');
const { ServerStatus } = require('../server-status');
const { DownloadHistory } = require('../download-history');
const { DownloadSettings } = require('../download-settings');
const { SkippedSongs } = require('../skipped-songs');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(condition) { const end = Date.now() + 7000; while (!condition()) { if (Date.now() > end) throw new Error('Condition timed out'); await delay(5); } }
async function fixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-peer-retry-api-'));
  const status = new ServerStatus(); const history = new DownloadHistory(path.join(root, 'history.json'));
  const client = new SoulseekWorkerClient('dummy', 'dummy', { workerFile: path.join(__dirname, 'fixtures/retry-native-worker.cjs'), workerData: { fixtureRoot: root } });
  const app = new Server({ status, soulseekClient: client, downloadHistory: history, downloadSettings: new DownloadSettings(path.join(root, 'settings.json')),
    skippedSongs: new SkippedSongs(path.join(root, 'skips.json')), downloadDirectoryFor: () => path.join(root, 'songs') });
  const listener = app.serveExpress(0); await once(listener, 'listening'); await client.waitReady();
  const call = async (route, body) => { const response = await fetch(`http://127.0.0.1:${listener.address().port}${route}`, { method: route === '/skips' ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }); assert.equal(response.status, 200); return response.json(); };
  const start = async artists => { const data = await call('/download', { playlistId: 'test', playlistName: 'Test', fileTypePreference: '.mp3', tracks: artists.map(artist => ({ uri: artist, artist, title: 'Song' })) }); return status.jobs.find(job => job.id === data.job.id); };
  return { root, status, history, client, call, start, close: async () => { await client.close(); await new Promise(resolve => listener.close(resolve)); } };
}

test('peer retries go through the real worker and server without consuming extra parallel slots or counting intermediate failures', async () => {
  const f = await fixture();
  try {
    const job = await f.start(['Success', 'AlwaysFail']); await until(() => job.state === 'completed');
    // The failed track receives one bounded post-batch retry pass; intermediate
    // peer attempts still do not consume separate worker requests.
    assert.equal(f.client.requestId, 3); assert.equal(f.client.restarts, 0);
    assert.equal(job.processed, 2); assert.equal(job.downloaded, 1); assert.equal(job.failed, 1);
    assert.equal(job.tracks[0].state, 'complete'); assert.equal(job.tracks[0].retryCount, 1); assert.match(job.tracks[0].message, /Completed after 1 different-peer retry/);
    assert.equal(job.tracks[1].retryCount, 3); assert.equal(job.tracks[1].retryPass, 1); assert.match(job.tracks[1].message, /four different-peer attempts failed/);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'songs')), ['Success - Song.mp3']);
    assert.ok(f.history.data.tracks['Success|.mp3']); assert.equal(f.history.data.tracks['AlwaysFail|.mp3'], undefined);
  } finally { await f.close(); }
});

test('skipping a song on a later peer cancels its retry while another parallel song completes normally', async () => {
  const f = await fixture();
  try {
    const job = await f.start(['HoldAfterRetry', 'Success']); await until(() => job.tracks[0].retryCount === 1 && job.tracks[0].state === 'downloading');
    const thread = f.client.worker.threadId;
    await f.call('/skips', { uri: 'HoldAfterRetry', artist: 'HoldAfterRetry', title: 'Song', skipped: true });
    await until(() => job.state === 'completed');
    assert.equal(f.client.worker.threadId, thread); assert.equal(job.omitted, 1); assert.equal(job.failed, 0); assert.equal(job.downloaded, 1);
    assert.deepEqual(fs.readdirSync(path.join(f.root, 'songs')), ['Success - Song.mp3']);
  } finally { await f.close(); }
});
