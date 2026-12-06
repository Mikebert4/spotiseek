const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { DownloadSettings } = require('../download-settings');
const { getDownloadDirectory, musicDirectory } = require('../download-paths');

function temporarySettings(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-default-folder-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  return { root, filename: path.join(root, 'download-settings.json') };
}

test('a clean native setup persists its Windows Music folder before history is written', t => {
  const { root, filename } = temporarySettings(t);
  const musicFolder = path.join(root, 'Música Library');
  const settings = new DownloadSettings(filename, musicFolder);
  assert.deepEqual(settings.snapshot(), { version: 1, revision: 0, parentFolder: musicFolder, parallelDownloads: 10 });
  assert.equal(getDownloadDirectory('fixture', 'Fixture playlist', settings.data.parentFolder),
    path.join(musicFolder, 'Fixture playlist [fixture]'));
  assert.equal(fs.existsSync(musicFolder), false, 'Setup should not create the Music folder.');
  fs.writeFileSync(path.join(root, 'download-history.json'), '{"version":1,"entries":{}}');
  const restarted = new DownloadSettings(filename, path.join(root, 'Another Default'));
  assert.deepEqual(restarted.snapshot(), settings.snapshot());
});

test('saved folders and concurrency win over the native default without a rewrite', t => {
  const { root, filename } = temporarySettings(t);
  const original = { version: 1, revision: 15, parentFolder: path.join(root, 'Saved Folder'), parallelDownloads: 7 };
  const bytes = JSON.stringify(original, null, 4);
  fs.writeFileSync(filename, bytes);
  assert.deepEqual(new DownloadSettings(filename, path.join(root, 'Redirected Music')).snapshot(), original);
  assert.equal(fs.readFileSync(filename, 'utf8'), bytes);
});

test('legacy history and launcher settings keep the old default when no location was saved', t => {
  for (const marker of ['download-history.json', 'settings.xml']) {
    const { root, filename } = temporarySettings(t);
    fs.writeFileSync(path.join(root, marker), 'synthetic marker');
    assert.equal(new DownloadSettings(filename, path.join(root, 'Redirected Music')).data.parentFolder, musicDirectory);
    assert.equal(fs.existsSync(filename), false);
  }
});

test('an invalid native default leaves no settings file and corrupt saved settings are preserved', t => {
  const { root, filename } = temporarySettings(t);
  assert.throws(() => new DownloadSettings(filename, 'relative'), /absolute path/);
  assert.equal(fs.existsSync(filename), false);
  fs.writeFileSync(filename, '{"version":1,"parentFolder":"relative"}');
  assert.throws(() => new DownloadSettings(filename, path.join(root, 'Music')), /unreadable/);
  assert.equal(fs.readFileSync(filename, 'utf8'), '{"version":1,"parentFolder":"relative"}');
});


test('a missing Music folder allows concurrency changes without accepting a new missing folder', t => {
  const { root, filename } = temporarySettings(t);
  const musicFolder = path.join(root, 'Not available');
  const settings = new DownloadSettings(filename, musicFolder);
  const updated = settings.update({ parentFolder: musicFolder, parallelDownloads: 7 });
  assert.equal(updated.parallelDownloads, 7);
  assert.equal(updated.parentFolder, musicFolder);
  assert.throws(() => settings.update({ parentFolder: path.join(root, 'Missing replacement') }), /cannot be reached/);
  assert.equal(fs.existsSync(musicFolder), false);
  assert.deepEqual(new DownloadSettings(filename).snapshot(), updated);
});
