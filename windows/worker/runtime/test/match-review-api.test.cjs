const test = require('node:test'); const assert = require('node:assert/strict');
const fs = require('node:fs'); const os = require('node:os'); const path = require('node:path'); const { once } = require('node:events');
const Server = require('../server'); const { ServerStatus } = require('../server-status'); const { DownloadHistory } = require('../download-history');
const { MatchMemory } = require('../match-memory'); const { DownloadSettings } = require('../download-settings'); const { SkippedSongs } = require('../skipped-songs');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const song = { uri: 'spotify:track:review', artist: 'ReviewArtist', title: 'Song', durationMs: 200000 };
async function until(condition) { const end = Date.now() + 5000; while (!condition()) { if (Date.now() > end) throw new Error('Condition timed out'); await new Promise(resolve => setTimeout(resolve, 10)); } }
async function fixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-review-api-')); const directory = path.join(root, 'songs');
  const history = new DownloadHistory(path.join(root, 'history.json')); const memory = new MatchMemory(path.join(root, 'matches.json')); const status = new ServerStatus();
  const marker = path.join(root, 'new-source');
  const client = new SoulseekWorkerClient('dummy', 'dummy', { workerFile: path.join(__dirname, 'fixtures/match-native-worker.cjs'), workerData: { fixtureRoot: root, newSourceMarker: marker } });
  const server = new Server({ status, soulseekClient: client, downloadHistory: history, matchMemory: memory,
    downloadSettings: new DownloadSettings(path.join(root, 'settings.json')), skippedSongs: new SkippedSongs(path.join(root, 'skips.json')), downloadDirectoryFor: () => directory });
  const listener = server.serveExpress(0); await once(listener, 'listening'); await client.waitReady();
  const call = async (route, body, origin) => {
    const response = await fetch(`http://127.0.0.1:${listener.address().port}${route}`, { method: body ? 'POST' : 'GET', headers: { 'Content-Type': 'application/json', ...(origin ? { Origin: origin } : {}) }, ...(body ? { body: JSON.stringify(body) } : {}) });
    return { status: response.status, data: await response.json() };
  };
  const start = async () => { const response = await call('/download', { playlistId: 'p', playlistName: 'P', fileTypePreference: '.mp3', tracks: [song] }); assert.equal(response.status, 200); await until(() => status.jobs[0].state === 'completed'); return status.jobs[0]; };
  return { root, directory, history, memory, status, client, marker, call, start, server, close: async () => { await client.close(); await new Promise(resolve => listener.close(resolve)); } };
}

test('an uncertain real-worker result frees its slot, persists a review, and only an approved saved candidate downloads', async () => {
  const f = await fixture();
  try {
    const batch = await f.start(); assert.equal(batch.needsReview, 1); assert.equal(batch.failed, 0); assert.equal(batch.downloaded, 0);
    assert.equal(batch.tracks[0].state, 'needs_review'); assert.deepEqual(fs.readdirSync(f.directory), []); assert.equal(f.client.getStatus().activeRequests, 0);
    const review = (await f.call('/status')).data.matchReviews[0]; assert.ok(review.candidates[0].score >= 75 && review.candidates[0].score < 90);
    assert.equal(new MatchMemory(f.memory.filename).reviews()[0].id, review.id);
    assert.equal((await f.call(`/matches/${review.id}/approve`, { candidateId: 'invented' })).status, 400);
    assert.equal((await f.call(`/matches/${review.id}/approve`, { candidateId: review.candidates[0].id }, 'https://unrelated.example')).status, 403);
    assert.equal((await f.call(`/matches/${review.id}/approve`, { candidateId: review.candidates[0].id })).status, 200);
    await until(() => f.status.jobs[0].state === 'completed');
    assert.equal(f.memory.reviews().length, 0); assert.equal(f.status.jobs[0].downloaded, 1); assert.equal(f.status.jobs[0].followup, true);
    assert.equal(f.memory.feedback(song.uri).accepted.length, 1);
    assert.deepEqual(fs.readFileSync(path.join(f.directory, 'ReviewArtist - Song.mp3')), Buffer.alloc(100, 7));
    assert.equal(f.history.data.tracks[`${song.uri}|.mp3`][0].source.user, 'ReviewPeer');
  } finally { await f.close(); }
});

test('Wrong version preserves the old filename in an archive, learns the source and content, and downloads a different version', async () => {
  const f = await fixture();
  try {
    await f.start(); const review = f.memory.reviews()[0];
    await f.call(`/matches/${review.id}/approve`, { candidateId: review.candidates[0].id }); await until(() => f.status.jobs[0].state === 'completed');
    fs.writeFileSync(f.marker, 'new source');
    const stat = fs.statSync(path.join(f.directory, 'ReviewArtist - Song.mp3'));
    const body = { track: song, playlistId: 'p', playlistName: 'P', fileTypePreference: '.mp3', expectedFileRevision: `${stat.size}:${stat.mtimeMs}` };
    const response = await f.call('/tracks/wrong-version', body);
    assert.equal(response.status, 200); await until(() => f.status.jobs[0].state === 'completed');
    assert.equal(f.status.jobs[0].downloaded, 1);
    const archiveFolder = fs.readdirSync(path.join(f.directory, 'Rejected versions'))[0];
    assert.deepEqual(fs.readFileSync(path.join(f.directory, 'Rejected versions', archiveFolder, 'ReviewArtist - Song.mp3')), Buffer.alloc(100, 7));
    assert.deepEqual(fs.readFileSync(path.join(f.directory, 'ReviewArtist - Song.mp3')), Buffer.alloc(100, 9));
    const restored = new MatchMemory(f.memory.filename); assert.equal(restored.feedback(song.uri).rejected.length, 1); assert.equal(restored.feedback(song.uri).hashes.length, 1);
    const records = new DownloadHistory(f.history.filename).data.tracks[`${song.uri}|.mp3`];
    assert.equal(records[0].source.user, 'BetterPeer'); assert.equal(f.client.restarts, 0);
    assert.equal((await f.call('/tracks/wrong-version', body)).status, 409);
    assert.equal(fs.readdirSync(path.join(f.directory, 'Rejected versions')).length, 1);
  } finally { await f.close(); }
});

test('rejecting suggestions remembers them and searches again without downloading a rejected file', async () => {
  const f = await fixture();
  try {
    await f.start(); const review = f.memory.reviews()[0]; fs.writeFileSync(f.marker, 'new source');
    assert.equal((await f.call(`/matches/${review.id}/reject`, {})).status, 200); await until(() => f.status.jobs[0].state === 'completed');
    assert.equal(f.status.jobs[0].downloaded, 1); assert.equal(f.memory.feedback(song.uri).rejected.length, 1);
    assert.deepEqual(fs.readFileSync(path.join(f.directory, 'ReviewArtist - Song.mp3')), Buffer.alloc(100, 9));
  } finally { await f.close(); }
});

test('shutdown during wrong-version hashing preserves the completed file', async t => {
  const f = await fixture();
  const { PassThrough } = require('node:stream');
  const pendingHash = new PassThrough();
  try {
    await f.start();
    const review = f.memory.reviews()[0];
    await f.call(`/matches/${review.id}/approve`, { candidateId: review.candidates[0].id });
    await until(() => f.status.jobs[0].state === 'completed');
    const filename = path.join(f.directory, 'ReviewArtist - Song.mp3');
    const original = fs.readFileSync(filename);
    const stat = fs.statSync(filename);
    let hashing = false;
    const openRead = fs.createReadStream;
    t.mock.method(fs, 'createReadStream', (file, ...args) => {
      if (file !== filename) return openRead(file, ...args);
      hashing = true;
      return pendingHash;
    });
    const request = f.call('/tracks/wrong-version', {
      track: song, playlistId: 'p', playlistName: 'P', fileTypePreference: '.mp3',
      expectedFileRevision: `${stat.size}:${stat.mtimeMs}`
    }).catch(error => error);
    await until(() => hashing);
    await f.server.shutdown();
    pendingHash.end(original);
    await request;
    await until(() => f.server.matchActions.size === 0);
    assert.deepEqual(fs.readFileSync(filename), original);
    assert.equal(fs.existsSync(path.join(f.directory, 'Rejected versions')), false);
    assert.equal(f.memory.feedback(song.uri).rejected.length, 0);
  } finally {
    pendingHash.destroy();
    await f.close();
  }
});
