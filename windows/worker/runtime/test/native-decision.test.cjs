const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { NativeDecisionExchange, decodeDecision } = require('../native-decision');
const { downloadSong } = require('../download-session');

const source = { user: 'fixture peer', file: 'Library\\LUCØ - Superstar.MP3', size: 248, slotsAvailable: true };
const selected = { kind: 'selected', match: { source, score: 95 } };

test('a native transfer requires slots and high confidence or approval of that exact peer/file', () => {
  assert.equal(decodeDecision(selected).selected.file, source.file);
  assert.equal(decodeDecision(selected).selected.fileType, '.mp3');
  const uncertain = { ...selected, match: { source, score: 86 } };
  assert.throws(() => decodeDecision(uncertain), /not approved/);
  assert.throws(() => decodeDecision(uncertain, { ...source, user: 'another fixture peer' }), /not approved/);
  assert.equal(decodeDecision(uncertain, source).match.score, 86);
  assert.throws(() => decodeDecision({ ...selected, match: { ...selected.match,
    source: { ...source, slotsAvailable: false } } }, source), /not approved/);
  assert.throws(() => decodeDecision({ ...selected, match: { ...selected.match,
    source: { ...source, file: 'Library\\unsafe.exe' } } }), /unsupported file type/);
});

test('a late answer or progress from a cancelled decision cannot affect the next attempt', async () => {
  const sent = [];
  const progress = [];
  const exchange = new NativeDecisionExchange(message => sent.push(message));
  const options = { track: { artist: 'LUCØ', title: 'Superstar' }, context: { excludedPeers: new Set() },
    busy: new Set(), onProgress: value => progress.push(value) };
  const first = new AbortController();
  const wait = exchange.request(1, { ...options, signal: first.signal });
  const firstId = sent[0].decisionId;
  first.abort();
  await assert.rejects(wait, { code: 'CANCELLED' });
  assert.deepEqual(sent[1], { type: 'decision-cancel', id: 1, decisionId: firstId });

  const second = new AbortController();
  const retry = exchange.request(1, { ...options, signal: second.signal });
  const secondId = sent[2].decisionId;
  assert.notEqual(secondId, firstId);
  exchange.receive({ type: 'decision-answer', decisionId: firstId, answer: { kind: 'failed', code: 'NOT_FOUND' } });
  exchange.receive({ type: 'decision-progress', decisionId: firstId, progress: 'stale' });
  exchange.receive({ type: 'decision-progress', decisionId: secondId, progress: 'current' });
  exchange.receive({ type: 'decision-answer', decisionId: secondId, answer: selected });
  assert.equal((await retry).selected.file, source.file);
  assert.deepEqual(progress, ['current']);
});

test('a second transfer with a stale match retries without disturbing the reserved source', { timeout: 5000 }, async t => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-native-reservation-'));
  t.after(() => {
    for (const name of fs.readdirSync(directory)) fs.unlinkSync(path.join(directory, name));
    fs.rmdirSync(directory);
  });
  const firstSource = decodeDecision(selected).selected;
  const alternate = { ...firstSource, user: 'alternate fixture peer' };
  const firstStarted = Promise.withResolvers();
  const busy = new Set();
  const transfers = [];
  const client = {
    download({ file, path: filename }, callback, stream) {
      transfers.push(file.user);
      const complete = () => {
        const data = Buffer.alloc(file.size, 8);
        fs.writeFileSync(filename, data);
        stream.push(data);
        callback(null);
      };
      if (file === firstSource) firstStarted.resolve(complete);
      else complete();
    }
  };
  const run = (title, find) => downloadSong({ artist: 'Fixture', title, directory, busy, client,
    searcher: { pacedQueues: true, find }, options: { findMatch: find, existingAction: 'download' } });
  const first = run('First track', async () => ({ selected: firstSource }));
  const completeFirst = await firstStarted.promise;
  try {
    const second = await run('Second track', async ({ context }) => ({
      selected: context.excludedPeers.has(firstSource.user) ? alternate : firstSource
    }));
    assert.equal(second.attempts, 2);
    assert.ok(busy.has(`${firstSource.user}_${firstSource.file}`));
    assert.deepEqual(transfers, [firstSource.user, alternate.user]);
  } finally {
    completeFirst();
    assert.equal((await first).status, 'downloaded');
  }
  assert.equal(busy.size, 0);
});
