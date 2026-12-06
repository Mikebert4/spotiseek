const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { once } = require('node:events');
const { RecentRequests, createMessagesClass, installCompatibility } = require('../soulseek-compat');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');
const Message = require('slsk-client/lib/message');

test('search deduplication stays bounded under 100,000 unique requests', () => {
  const cache = new RecentRequests();
  for (let i = 0; i < 100000; i++) { assert.equal(cache.indexOf('request-' + i), -1); cache.push('request-' + i); }
  assert.equal(cache.length, 10000);
  assert.equal(cache.indexOf('request-0'), -1);
  assert.equal(cache.indexOf('request-99999'), 0);
  assert.equal(cache.indexOf('x'.repeat(5000)), 0);
  cache.push('x'.repeat(5000));
  assert.equal(cache.length, 10000);
});

test('old search requests expire and duplicate requests do not grow the cache', () => {
  let now = 0;
  const cache = new RecentRequests({ ttlMs: 100, maxEntries: 2, now: () => now });
  cache.push('a'); cache.push('a');
  assert.equal(cache.length, 1);
  now = 101;
  assert.equal(cache.indexOf('a'), -1);
  assert.equal(cache.length, 0);
});

function packet(number) { const value = Buffer.alloc(8); value.writeUInt32LE(4, 0); value.writeUInt32LE(number, 4); return value; }
function parser(options) {
  const stats = { messages: 0, invalidMessages: 0, droppedBuffers: 0 };
  const Class = createMessagesClass(Message, stats, options);
  return { instance: new Class(), stats };
}

test('message parsing preserves split headers, split bodies and packet order', async () => {
  const { instance } = parser();
  const values = [];
  instance.on('message', message => values.push(message.data.readUInt32LE(4)));
  const data = Buffer.concat([packet(1), packet(2), packet(3)]);
  instance.write(data.subarray(0, 2));
  instance.write(data.subarray(2, 7));
  instance.write(data.subarray(7));
  instance.end();
  await once(instance, 'finish');
  assert.deepEqual(values, [1, 2, 3]);
});

test('a large packet batch yields instead of recursively monopolising the event loop', async () => {
  const { instance, stats } = parser();
  let yielded = false;
  let seen = 0;
  instance.on('message', () => { seen++; });
  setImmediate(() => { yielded = true; });
  instance.write(Buffer.concat(Array.from({ length: 10000 }, (_, i) => packet(i))));
  assert.ok(seen <= 128);
  instance.end();
  await once(instance, 'finish');
  assert.equal(yielded, true);
  assert.equal(seen, 10000);
  assert.equal(stats.messages, 10000);
});

test('oversized and malformed peer messages are discarded without crashing', async () => {
  const first = parser({ maxFrameBytes: 100 });
  const invalid = Buffer.alloc(4); invalid.writeUInt32LE(1000);
  first.instance.write(invalid); first.instance.end();
  await once(first.instance, 'finish');
  assert.equal(first.stats.invalidMessages, 1);
  const second = parser();
  second.instance.on('message', () => { throw new Error('bad peer data'); });
  second.instance.write(packet(1)); second.instance.end();
  await once(second.instance, 'finish');
  assert.equal(second.stats.invalidMessages, 1);
});

test('queued peer input has a fixed memory ceiling', async () => {
  const { instance, stats } = parser({ maxQueuedBytes: 100, framesPerTurn: 1 });
  instance.write(Buffer.concat(Array.from({ length: 10 }, (_, i) => packet(i))));
  instance.write(Buffer.concat(Array.from({ length: 10 }, (_, i) => packet(i))));
  instance.end();
  await once(instance, 'finish');
  assert.equal(stats.droppedBuffers, 1);
  assert.equal(instance.rest.length, 0);
});

test('compatibility fixes load on startup without changing installed dependency files', () => {
  const stack = require('slsk-client/lib/stack');
  const modulePath = require.resolve('slsk-client/lib/messages');
  const original = require(modulePath);
  const originalRequests = stack.peerSearchRequests;
  const originalBytes = fs.readFileSync(modulePath);
  try {
    const getStats = installCompatibility();
    assert.ok(stack.peerSearchRequests instanceof RecentRequests);
    assert.notEqual(require(modulePath), original);
    assert.equal(getStats().cacheLimit, 10000);
    assert.deepEqual(fs.readFileSync(modulePath), originalBytes);
  } finally { stack.peerSearchRequests = originalRequests; require.cache[modulePath].exports = original; }
});

const fixtureFile = path.join(__dirname, 'fixtures', 'fake-soulseek-worker.cjs');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(check, ms = 6000) { const end = Date.now() + ms; while (!check()) { if (Date.now() > end) throw new Error('condition timed out'); await delay(20); } }
function broker(options = {}) { return new SoulseekWorkerClient('dummy', 'dummy', { workerFile: fixtureFile, heartbeatTimeoutMs: 600, restartDelayMs: 20, readyTimeoutMs: 5000, requestTimeoutMs: 3000, ...options }); }

test('a stalled Soulseek worker cannot freeze the real HTTP status endpoint', async () => {
  const client = broker();
  const Server = require('../server');
  const app = new Server({ soulseekClient: client, downloadHistory: {} }).serveExpress(0);
  await once(app, 'listening');
  try {
    await client.waitReady();
    const result = client.download('hang', 'Song', '.mp3', 'unused').catch(error => error);
    await delay(80);
    for (let i = 0; i < 4; i++) {
      const response = await fetch(`http://127.0.0.1:${app.address().port}/status`, { signal: AbortSignal.timeout(1500) });
      assert.equal(response.status, 200);
      assert.equal((await response.json()).version, 1);
    }
    assert.ok(await result instanceof Error);
    assert.ok(client.restarts >= 1);
  } finally { await client.close(); await new Promise(resolve => app.close(resolve)); }
});

test('an interrupted request is retried once after a worker restart', async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-worker-test-'));
  const client = broker({ workerData: { marker: path.join(directory, 'once') } });
  try {
    const result = await client.download('recover', 'Song', '.mp3', 'unused');
    assert.equal(result.status, 'downloaded');
    assert.equal(client.restarts, 1);
  } finally { await client.close(); }
});

test('normal transfer failures are returned without restarting a healthy worker', async () => {
  const client = broker();
  try {
    await assert.rejects(client.download('error', 'Song', '.mp3', 'unused'), /fixture transfer error/);
    assert.equal(client.restarts, 0);
    assert.equal((await client.download('ok', 'Song', '.mp3', 'unused')).status, 'downloaded');
  } finally { await client.close(); }
});

test('repeated crashes stop automatic recovery instead of looping indefinitely', async () => {
  const client = broker({ maxRestarts: 2, workerData: { crashOnStart: true } });
  try {
    await until(() => client.state === 'failed');
    assert.equal(client.restarts, 2);
    assert.equal(client.worker, null);
    await assert.rejects(client.download('ok', 'Song', '.mp3', 'unused'), /stopped/);
  } finally { await client.close(); }
});

test('closing the broker stops the worker and rejects queued work', async () => {
  const client = broker();
  await client.waitReady();
  const pending = client.download('hang', 'Song', '.mp3', 'unused').catch(error => error);
  await delay(30);
  await client.close();
  assert.ok(await pending instanceof Error);
  assert.equal(client.worker, null);
  assert.equal(client.state, 'stopped');
});
