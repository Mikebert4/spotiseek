const test = require('node:test');
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { QueryTickets } = require('../query-tickets');
const { SoulseekWorkerClient } = require('../soulseek-worker-client');

const id = () => randomUUID().replaceAll('-', '');
const query = { query: 'LUCØ Superstar', timeoutMs: 3500, queueTimeoutMs: 2000, fresh: false };

test('tickets forward exact queries and retain the actual worker pacing and result metadata', async () => {
  let request;
  let complete;
  const tickets = new QueryTickets((text, milliseconds, fresh, consumer) => {
    request = { text, milliseconds, fresh, consumer };
    consumer.onQueued({ searchWaitReason: 'restriction', searchQueuePosition: 1, searchWaitUntil: 4000 });
    return new Promise(resolve => { complete = resolve; });
  }, () => 1000);
  try {
    const key = id();
    assert.equal(tickets.start(key, query).status, 202);
    assert.equal(tickets.start(key, query).status, 409);
    await Promise.resolve();
    assert.equal(request.text, query.query);
    assert.equal(request.milliseconds, 3500);
    assert.equal(request.fresh, false);
    assert.equal(request.consumer.queueDeadline, 3000);
    assert.equal(tickets.read(key).queue.searchWaitReason, 'restriction');
    request.consumer.onStarted();
    assert.equal(tickets.read(key).phase, 'searching');
    complete({ queuedMs: 1200, queryMs: 400, cacheHit: false,
      results: [
        { user: 'fixture', file: 'Track.mp3', size: 100, duration: 220, slots: true, speed: 3, bitrate: 320 },
        { user: 'fixture', file: 'Unsafe size.mp3', size: Number.MAX_SAFE_INTEGER + 1 }
      ] });
    await tickets.tickets.get(key).finished;
    assert.deepEqual(tickets.read(key), { phase: 'complete', queuedMs: 1200, queryMs: 400, cacheHit: false,
      sources: [{ user: 'fixture', file: 'Track.mp3', size: 100, durationSeconds: 220, slotsAvailable: true,
        speed: 3, bitrate: '320', fileType: undefined }] });
  } finally { tickets.close(); }
});

test('ticket cap, explicit removal, and idle expiration do not leave query consumers active', async () => {
  let now = 0;
  const signals = [];
  const tickets = new QueryTickets((text, ms, fresh, { signal }) => {
    signals.push(signal);
    return new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }));
  }, () => now);
  try {
    assert.equal(tickets.start(id(), { ...query, query: 'bad\nquery' }).status, 400);
    const keys = Array.from({ length: 20 }, id);
    for (const key of keys) assert.equal(tickets.start(key, query).status, 202);
    assert.equal(tickets.start(id(), query).status, 429);
    await Promise.resolve();
    assert.equal(signals.length, 20);
    tickets.remove(keys[0]);
    assert.ok(signals[0].aborted);
    const delayed = id();
    tickets.remove(delayed);
    assert.equal(tickets.start(delayed, query).status, 409);
    now = 20000;
    assert.ok(tickets.read(keys[1]));
    now = 30000;
    tickets.expire();
    assert.ok(!signals[1].aborted);
    assert.ok(signals.slice(2).every(signal => signal.aborted));
    tickets.close();
    assert.ok(signals.every(signal => signal.aborted));
  } finally { tickets.close(); }
});

test('retiring a match decision aborts its outstanding query without cancelling unrelated queries', async () => {
  const owner = new AbortController();
  const owned = id(), independent = id();
  const signals = [];
  const tickets = new QueryTickets((text, ms, fresh, { signal }) => {
    signals.push(signal);
    return new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }));
  });
  try {
    assert.equal(tickets.start(owned, query, owner.signal).status, 202);
    assert.equal(tickets.start(independent, query).status, 202);
    await Promise.resolve();
    assert.equal(signals.length, 2);
    owner.abort();
    assert.equal(tickets.read(owned), null);
    assert.ok(signals[0].aborted);
    assert.ok(!signals[1].aborted);
    assert.equal(tickets.start(id(), query, owner.signal).status, 404);
  } finally { tickets.close(); }
});

test('a query progresses while the only transfer slot is occupied', { timeout: 8000 }, async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-query-lane-'));
  const queryLog = path.join(root, 'queries.jsonl');
  const client = new SoulseekWorkerClient('fixture', 'fixture', {
    workerFile: path.join(__dirname, 'fixtures/fake-query-worker.cjs'),
    maxConcurrent: 1,
    workerData: { queryLog }
  });
  const controller = new AbortController();
  try {
    let signalStarted;
    const started = new Promise(resolve => { signalStarted = resolve; });
    const transfer = client.downloadWithSignal(controller.signal, 'Fixture', 'Song', '.mp3', root, signalStarted)
      .catch(error => error);
    await started;
    assert.equal(client.slots, 1);
    const result = await client.searchQuery('luco superstar', 1000, false, {
      signal: AbortSignal.timeout(3000), onQueued() {}, onStarted() {}
    });
    assert.equal(result.results[0].file, 'LUCO - Superstar.mp3');
    assert.equal(client.slots, 1);
    controller.abort();
    assert.equal((await transfer).code, 'CANCELLED');
    await client.waitForCancellation(controller.signal);
  } finally {
    controller.abort();
    await client.close();
    if (fs.existsSync(queryLog)) fs.unlinkSync(queryLog);
    fs.rmdirSync(root);
  }
});
