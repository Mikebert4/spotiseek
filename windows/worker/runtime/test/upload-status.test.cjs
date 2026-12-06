const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');

test('the actual Soulseek connection is given no shared folders', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-upload-status-'));
  const pathsFile = require.resolve('../download-paths');
  const originalPaths = require(pathsFile);
  const clientFile = require.resolve('slsk-client');
  const originalClient = require(clientFile);
  let connection;
  try {
    require.cache[pathsFile].exports = { ...originalPaths, likedSongsDirectory: root };
    require.cache[clientFile].exports = { connect(options, callback) { connection = options; callback(null, {}); } };
    const Slsk = require('../slsk');
    const client = new Slsk('fixture-user', 'fixture-password', { pacing: { filename: null, intervalMs: 0 } });
    assert.ok(client.client);
    assert.deepEqual(connection.sharedFolders, []);
    assert.ok(Object.isFrozen(connection.sharedFolders));
    assert.deepEqual(fs.readdirSync(root), []);
  } finally {
    require.cache[pathsFile].exports = originalPaths;
    require.cache[clientFile].exports = originalClient;
  }
});

test('HTTP status distinguishes uploads from our ten active downloads and does not expose shares', async () => {
  const Server = require('../server');
  const workerStatus = { state: 'ready', activeRequests: 10, messages: 5000 };
  const app = new Server({
    soulseekClient: { getStatus: () => workerStatus },
    downloadHistory: {},
    skippedSongs: { snapshot: () => ({ tracks: [] }) },
    downloadSettings: { snapshot: () => ({}) },
  }).serveExpress(0);
  await once(app, 'listening');
  try {
    const url = `http://127.0.0.1:${app.address().port}/status`;
    const response = await fetch(url);
    assert.equal(response.status, 200);
    assert.equal(response.headers.get('cache-control'), 'no-store');
    const body = await response.json();
    assert.equal(body.worker.activeRequests, 10);
    assert.deepEqual(body.uploads, { supported: false, activeConnections: 0, allowedConnections: 0, sharedFolders: 0 });
    workerStatus.state = 'restarting';
    assert.deepEqual((await (await fetch(url)).json()).uploads, body.uploads);
    assert.equal((await fetch(url, { headers: { Origin: 'https://unrelated.example' } })).status, 403);
  } finally { await new Promise(resolve => app.close(resolve)); }
});
