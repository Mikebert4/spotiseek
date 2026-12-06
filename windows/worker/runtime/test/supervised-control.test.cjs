const test = require('node:test');
const assert = require('node:assert/strict');
const { PassThrough } = require('node:stream');
const { once } = require('node:events');
const Server = require('../server');
const { ServerStatus } = require('../server-status');
const { attachShutdownControl } = require('../supervised-control');

const delay = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
async function until(predicate) {
  const deadline = Date.now() + 2000;
  while (!predicate()) {
    if (Date.now() >= deadline) throw new Error('Timed out waiting for shutdown test condition.');
    await delay(5);
  }
}

test('parent shutdown command is private, idempotent and exits only after cleanup', async () => {
  const input = new PassThrough();
  const order = [];
  const server = { async shutdown() { order.push('cleanup'); } };
  const control = attachShutdownControl(input, server, { exit: code => order.push(`exit:${code}`) });
  input.write('not-a-command\nshutdown\nshutdown\n');
  await until(() => control.shutdownPromise !== null);
  await control.shutdownPromise;
  assert.deepEqual(order, ['cleanup', 'exit:0']);
  control.close();
  input.destroy();
});

test('parent shutdown failure reports failure and uses a nonzero exit code', async () => {
  const input = new PassThrough();
  const exits = [], logs = [];
  const control = attachShutdownControl(input, { async shutdown() { throw new Error('cleanup failed'); } }, {
    exit: code => exits.push(code), log: message => logs.push(message),
  });
  input.write('shutdown\n');
  await until(() => control.shutdownPromise !== null);
  await control.shutdownPromise;
  assert.deepEqual(exits, [1]);
  assert.deepEqual(logs, ['SpotifySeek worker shutdown failed: cleanup failed']);
  control.close();
  input.destroy();
});

test('captured worker console output is redacted before it reaches the parent process', () => {
  const status = new ServerStatus({ secrets: ['fixture-secret'] });
  const original = console.log;
  const forwarded = [];
  console.log = (...args) => forwarded.push(args.join(' '));
  const restore = status.captureConsole();
  try { console.log('callback access_token=fixture-secret and Authorization: Bearer abcDEF123=='); }
  finally { restore(); console.log = original; }

  assert.equal(status.logs.length, 1);
  assert.ok(!status.logs[0].message.includes('fixture-secret'));
  assert.ok(!forwarded[0].includes('fixture-secret'));
  assert.ok(!forwarded[0].includes('abcDEF123=='));
});

test('server shutdown cancels jobs, closes the local listener and awaits the worker once', async () => {
  const status = new ServerStatus();
  const job = status.startJob({ playlistName: 'fixture', playlistId: 'fixture', total: 1, directory: 'unused', tracks: [] });
  const finishJob = {};
  finishJob.promise = new Promise(resolve => { finishJob.resolve = resolve; });
  const jobControl = new AbortController();
  const transfer = new AbortController();
  jobControl.active = new Map([['track', { controller: transfer }]]);
  jobControl.finished = finishJob.promise;
  jobControl.signal.addEventListener('abort', () => transfer.abort(), { once: true });
  let closeCalls = 0;
  const app = new Server({
    status,
    soulseekClient: { async close() { closeCalls++; finishJob.resolve(); }, getStatus: () => ({}) },
    downloadSettings: { data: { parentFolder: 'unused', parallelDownloads: 10 } },
    downloadHistory: {},
    matchMemory: { reviews: () => [] },
    skippedSongs: { snapshot: () => ({ tracks: [] }) },
    downloadDirectoryFor: () => 'unused',
  });
  const listener = app.serveExpress(0);
  await once(listener, 'listening');
  app.jobControls.set(job.id, jobControl);

  await Promise.all([app.shutdown(), app.shutdown()]);

  assert.equal(job.state, 'cancelling');
  assert.equal(jobControl.signal.aborted, true);
  assert.equal(transfer.signal.aborted, true);
  assert.equal(listener.listening, false);
  assert.equal(closeCalls, 1);
  assert.equal(app.shuttingDown, true);
});
