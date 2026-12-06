const test = require('node:test');
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { TransferJournal } = require('../transfer-journal');

function withFixture(action) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-journal-'));
  try { action(root); }
  finally {
    if (path.dirname(path.resolve(root)) === path.resolve(os.tmpdir()) &&
        path.basename(root).startsWith('spotifyseek-journal-')) {
      fs.rmSync(root, { recursive: true, force: true });
    }
  }
}

function partial(directory) {
  return path.join(directory, '.Track.mp3.' + randomUUID() + '.partial');
}

test('recovery removes only a registered partial and leaves unregistered files alone', () => withFixture(root => {
  const filename = path.join(root, 'active-transfers.json');
  const owned = partial(root);
  const unregistered = partial(root);
  const complete = path.join(root, 'Track.mp3');
  const journal = new TransferJournal(filename);
  journal.record(owned);
  fs.writeFileSync(owned, 'incomplete');
  fs.writeFileSync(unregistered, 'different partial fixture');
  fs.writeFileSync(complete, 'completed fixture');

  const restarted = new TransferJournal(filename);
  assert.deepEqual(restarted.recover(), { removed: 1, pending: 0 });
  assert.equal(fs.existsSync(owned), false);
  assert.equal(fs.readFileSync(unregistered, 'utf8'), 'different partial fixture');
  assert.equal(fs.readFileSync(complete, 'utf8'), 'completed fixture');
  assert.deepEqual(new TransferJournal(filename).recover(), { removed: 0, pending: 0 });
}));

test('recovery preserves a similarly named file in a replacement directory', () => withFixture(root => {
  const original = path.join(root, 'playlist');
  fs.mkdirSync(original);
  const name = partial(original);
  const journal = new TransferJournal(path.join(root, 'active-transfers.json'));
  journal.record(name);
  const old = path.join(root, 'old playlist');
  fs.renameSync(original, old);
  fs.mkdirSync(original);
  fs.writeFileSync(name, 'different file at the same name');

  assert.deepEqual(journal.recover(), { removed: 0, pending: 1 });
  assert.equal(fs.readFileSync(name, 'utf8'), 'different file at the same name');
}));

test('recording failure does not overwrite existing recovery records and regular songs cannot be registered', () => withFixture(root => {
  const filename = path.join(root, 'active-transfers.json');
  const journal = new TransferJournal(filename);
  const first = partial(root);
  journal.record(first);
  const previous = fs.readFileSync(filename);
  assert.throws(() => journal.record(path.join(root, 'Completed.mp3')), /valid temporary path/);
  assert.deepEqual(fs.readFileSync(filename), previous);
  journal.forgetIfMissing(first);
  assert.deepEqual(JSON.parse(fs.readFileSync(filename, 'utf8')).entries, []);
}));
