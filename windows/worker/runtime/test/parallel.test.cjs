const test = require('node:test');
const assert = require('node:assert/strict');
const { TransferBudget } = require('../transfer-budget');
const { BatchRunner } = require('../batch-runner');
const { DownloadSettings } = require('../download-settings');
const { createFileTransfer, releaseTransfer } = require('../transfer-adapter');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const net = require('node:net');
const { once } = require('node:events');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

test('a progressing song passes 90 seconds, stops at four minutes, and only stalls on unchanged bytes', () => {
  let now = 0; const budget = new TransferBudget({ now: () => now });
  for (now = 10000; now < 240000; now += 10000) { budget.progress(now); assert.equal(budget.snapshot().error, null); }
  assert.equal(budget.snapshot().extended, true);
  assert.equal(budget.snapshot().error.code, 'MAX_DURATION');
  const stalled = new TransferBudget({ now: () => now }); stalled.progress(1);
  now += 29000; stalled.progress(1); assert.equal(stalled.snapshot().error, null);
  now += 1000; assert.equal(stalled.snapshot().error.code, 'STALLED');
});

test('final grace is one fixed 30-second window, can extend past four minutes, and cannot exceed 4m30s', () => {
  let now = 0; const budget = new TransferBudget({ now: () => now });
  for (now = 10000; now <= 230000; now += 10000) budget.progress(now);
  now = 239000; budget.progress(500000); assert.equal(budget.grantFinalGrace(), true);
  assert.equal(budget.graceDeadline, 269000);
  now = 250000; budget.progress(600000); assert.equal(budget.grantFinalGrace(), false); assert.equal(budget.snapshot().error, null);
  now = 269000; budget.progress(700000); assert.equal(budget.snapshot().error.code, 'FINAL_WINDOW');
  now = 0; const ceiling = new TransferBudget({ now: () => now });
  now = 239999; ceiling.progress(1); ceiling.grantFinalGrace(); assert.ok(ceiling.graceDeadline <= 270000);
});

test('no-data sources and stalled transfers never qualify for final grace', () => {
  let now = 0; const budget = new TransferBudget({ now: () => now });
  assert.equal(budget.grantFinalGrace(), false); now = 90000; assert.equal(budget.snapshot().error.code, 'NO_PROGRESS');
  now = 0; const stalled = new TransferBudget({ now: () => now }); stalled.progress(1); now = 30000;
  assert.equal(stalled.grantFinalGrace(), false); assert.equal(stalled.snapshot().error.code, 'STALLED');
});

test('the batch runner defaults to bounded work: ten start together and a slow song does not block later songs', async () => {
  let releaseSlow; const slow = new Promise(resolve => { releaseSlow = resolve; });
  let active = 0, peak = 0; const started = []; let tail = 0;
  const runner = new BatchRunner(Array.from({ length: 16 }, (_, i) => i), 10, { onTail: () => { tail++; } });
  const result = runner.run(async index => {
    started.push(index); active++; peak = Math.max(peak, active);
    if (!index) { runner.update(index, { state: 'downloading', extended: true }); await slow; }
    else await delay(5);
    active--;
  });
  await delay(35); assert.equal(peak, 10); assert.ok(started.includes(15)); assert.equal(tail, 1);
  releaseSlow(); await result; assert.equal(active, 0);
});

test('a lower admission limit drains excess work without cancelling it and capacity returns when the limit rises', async () => {
  let limit = 20;
  const slots = Array.from({ length: 40 }, () => Promise.withResolvers());
  const started = [];
  const runner = new BatchRunner(slots, 20, { getLimit: () => limit });
  const batch = runner.run((slot, index) => { started.push(index); return slot.promise; });
  try {
    assert.equal(started.length, 20);
    limit = 8;
    for (const slot of slots.slice(0, 12)) slot.resolve();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(runner.active.size, 8);
    assert.equal(started.length, 20, 'an existing slot must not admit another song at the reduced limit');

    slots[12].resolve();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(runner.active.size, 8);
    assert.equal(started.length, 21);

    limit = 20;
    slots[13].resolve();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(runner.active.size, 20);
    assert.deepEqual(started, Array.from({ length: 34 }, (_, index) => index));
  } finally {
    for (const slot of slots) slot.resolve();
    await batch;
  }
  assert.equal(started.length, 40);
});

test('final grace waits for queued and normal work, fires once, and cancellation leaves queued songs untouched', async () => {
  let tail = 0; const abort = new AbortController();
  const runner = new BatchRunner([0, 1, 2], 2, { signal: abort.signal, onTail: () => { tail++; } });
  let release; const held = new Promise(resolve => { release = resolve; });
  const result = runner.run(async index => { if (!index) { runner.update(index, { state: 'downloading', extended: true }); await held; } else { abort.abort(); } });
  await delay(5); assert.equal(tail, 0); assert.equal(runner.next, 2); release(); await result;
});

test('parallel settings default to ten, persist, preserve the folder, and reject invalid values', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-parallel-settings-'));
  const filename = path.join(root, 'settings.json');
  fs.writeFileSync(filename, JSON.stringify({ version: 1, revision: 0, parentFolder: root }));
  const settings = new DownloadSettings(filename); assert.equal(settings.data.parallelDownloads, 10);
  settings.update({ parallelDownloads: 4 });
  assert.equal(new DownloadSettings(filename).data.parallelDownloads, 4); assert.equal(settings.data.parentFolder, root);
  for (const value of [0, 21, 1.5, '10', null]) assert.throws(() => settings.update({ parallelDownloads: value }), /whole number/);
});

async function socketFixture({ stopFirst = false, truncated = false } = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-parallel-sockets-'));
  const stack = { currentLogin: 'fixture', download: {}, downloadTokens: {} };
  const payload = Buffer.alloc(256, 42); let number = 0; const sockets = new Set(); const timers = new Set();
  const listener = net.createServer(socket => {
    sockets.add(socket); socket.on('close', () => sockets.delete(socket));
    const index = number++; const token = index ? '02000000' : '01000000';
    socket.on('error', () => {});
    const header = Buffer.from(token, 'hex'); socket.write(header.subarray(0, 1));
    const timer = setTimeout(() => {
      timers.delete(timer); socket.write(Buffer.concat([header.subarray(1), payload.subarray(0, 40)]));
      if (truncated) { socket.end(); return; }
      if (stopFirst && !index) return;
      const finish = setTimeout(() => { timers.delete(finish); if (!socket.destroyed) socket.write(payload.subarray(40)); }, 25);
      timers.add(finish);
    }, 5); timers.add(timer);
  });
  listener.listen(0, '127.0.0.1'); await once(listener, 'listening');
  const factory = createFileTransfer({ stack, messageFactory: { to: { peer: { pierceFw: () => ({ getBuff: () => Buffer.alloc(1) }) } } } });
  const start = index => {
    const file = { user: 'peer', file: `Song${index}` }; const token = index ? '02000000' : '01000000';
    let done; const result = new Promise(resolve => { done = resolve; });
    const progress = []; const record = { path: path.join(root, `song${index}.partial`), expectedSize: payload.length, cb: error => done(error), stream: { push: chunk => { if (chunk) progress.push(chunk.length); } } };
    stack.download[`peer_Song${index}`] = record; stack.downloadTokens[token] = { ...file, size: payload.length };
    factory('127.0.0.1', listener.address().port, 'unused', 'peer', false);
    return { file, record, result, progress };
  };
  return { root, payload, stack, start, close: async () => { for (const timer of timers) clearTimeout(timer); for (const socket of sockets) socket.destroy(); await new Promise(resolve => listener.close(resolve)); } };
}

test('real parallel file sockets stream fragmented/coalesced token data to separate files without buffering whole songs', async () => {
  const f = await socketFixture();
  try {
    const a = f.start(0); const b = f.start(1);
    assert.deepEqual(await Promise.all([a.result, b.result]), [null, null]);
    for (const item of [a, b]) { assert.deepEqual(fs.readFileSync(item.record.path), f.payload); assert.equal(item.progress.reduce((sum, n) => sum + n, 0), 256); await releaseTransfer(f.stack, item.file, item.record); }
    assert.equal(Object.keys(f.stack.download).length, 0); assert.equal(Object.keys(f.stack.downloadTokens).length, 0);
  } finally { await f.close(); }
});

test('cancelling one real socket leaves the other transfer running and closes the cancelled file handle', async () => {
  const f = await socketFixture({ stopFirst: true });
  try {
    const a = f.start(0); const b = f.start(1); await delay(20);
    await releaseTransfer(f.stack, a.file, a.record); fs.unlinkSync(a.record.path);
    assert.equal(await b.result, null); assert.deepEqual(fs.readFileSync(b.record.path), f.payload);
    await releaseTransfer(f.stack, b.file, b.record);
    assert.equal(Object.keys(f.stack.downloadTokens).length, 0);
  } finally { await f.close(); }
});

test('an early remote disconnect is a failed incomplete transfer, never a completed download', async () => {
  const f = await socketFixture({ truncated: true });
  try {
    const a = f.start(0); assert.match((await a.result).message, /before the file was complete/);
    const size = fs.statSync(a.record.path).size; assert.ok(size < f.payload.length);
    await delay(20); assert.equal(fs.statSync(a.record.path).size, size);
    await releaseTransfer(f.stack, a.file, a.record);
  } finally { await f.close(); }
});
