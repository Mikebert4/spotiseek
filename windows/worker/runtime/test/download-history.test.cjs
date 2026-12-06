const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const Module = require('node:module');
const { DownloadHistory } = require('../download-history');

function fixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-history-test-'));
  const a = path.join(root, 'Playlist A'); const b = path.join(root, 'Playlist B');
  fs.mkdirSync(a); fs.mkdirSync(b);
  return { root, a, b, historyFile: path.join(root, 'history.json') };
}

test('history survives restarts, skips completed files and copies with unchanged filenames', () => {
  const f = fixture();
  const filename = path.join(f.a, 'Original filename.mp3');
  fs.writeFileSync(filename, 'completed fixture');
  let history = new DownloadHistory(f.historyFile);
  history.record('track', '.mp3', filename);
  history = new DownloadHistory(f.historyFile);
  assert.equal(history.reuse('track', '.mp3', f.a).status, 'already downloaded');
  const copy = history.reuse('track', '.mp3', f.b);
  assert.equal(path.basename(copy.path), 'Original filename.mp3');
  assert.deepEqual(fs.readFileSync(copy.path), fs.readFileSync(filename));
  assert.equal(history.reuse('track', '.flac', f.a), null);
});

test('existing destination files count as downloaded even when contents or size differ', () => {
  const f = fixture();
  const filename = path.join(f.a, 'Original filename.mp3');
  const history = new DownloadHistory(f.historyFile);
  fs.writeFileSync(filename, 'completed fixture');
  history.record('track', '.mp3', filename);
  const conflict = path.join(f.b, path.basename(filename));
  fs.writeFileSync(conflict, 'keep this');
  assert.equal(history.reuse('track', '.mp3', f.b).status, 'already downloaded');
  assert.equal(fs.readFileSync(conflict, 'utf8'), 'keep this');
  fs.writeFileSync(filename, 'changed');
  assert.equal(history.reuse('track', '.mp3', f.a).status, 'already downloaded');
  fs.unlinkSync(filename);
  fs.unlinkSync(conflict);
  assert.equal(history.reuse('track', '.mp3', f.a), null);
});

test('simultaneous requests for a track are serialised before history checks', async () => {
  const f = fixture(); const history = new DownloadHistory(f.historyFile);
  let transfers = 0;
  const download = () => history.withTrack('track', '.mp3', async () => {
    if (history.reuse('track', '.mp3', f.a)) return;
    transfers++;
    await new Promise(resolve => setTimeout(resolve, 10));
    const filename = path.join(f.a, 'Same filename.mp3');
    fs.writeFileSync(filename, 'complete'); history.record('track', '.mp3', filename);
  });
  await Promise.all([download(), download()]);
  assert.equal(transfers, 1);
});

function fakeSlsk(directory, mode) {
  const filename = require.resolve('../slsk');
  const loaded = new Module(filename, module);
  loaded.filename = filename;
  loaded.paths = Module._nodeModulePaths(path.dirname(filename));
  const content = Buffer.from('complete fixture');
  const fake = {
    search(options, callback) { callback(null, [{ user: 'FixturePeer', file: 'Artist - Song.mp3', slots: true, speed: 10, size: content.length }]); },
    download(options, callback, stream) {
      if (mode === 'existing') throw new Error('An existing song must not be downloaded again.');
      if (mode === 'progress') { stream.push(content.subarray(0, 5)); stream.push(content.subarray(5)); stream.push(null); }
      fs.writeFileSync(options.path, mode === 'truncated' ? 'short' : content); callback(null, {});
    },
  };
  loaded.require = name => name === 'slsk-client' ? { connect(options, callback) { callback(null, fake); } }
    : name === './download-paths' ? { likedSongsDirectory: directory, safePathPart: require('../download-paths').safePathPart }
    : Module.prototype.require.call(loaded, name);
  loaded._compile(fs.readFileSync(filename, 'utf8'), filename);
  return new loaded.exports('dummy', 'dummy', { pacing: { filename: null, intervalMs: 0 } });
}

test('complete transfers keep their intended filename and incomplete transfers are not promoted', async () => {
  const f = fixture();
  const complete = await fakeSlsk(f.a, 'complete').download('Artist', 'Song', '.mp3', f.a);
  assert.equal(path.basename(complete.path), 'Artist - Song.mp3');
  assert.equal(complete.status, 'downloaded');
  await assert.rejects(fakeSlsk(f.b, 'truncated').download('Artist', 'Song', '.mp3', f.b), /Incomplete download/);
  assert.deepEqual(fs.readdirSync(f.b), []);
});

test('an unrecorded differently sized song in the destination is recognised before searching or connecting', async () => {
  const f = fixture();
  const existing = path.join(f.a, 'Artist - Song.mp3'); fs.writeFileSync(existing, 'a different encoding');
  const client = fakeSlsk(f.a, 'existing');
  client.client = null;
  const result = await client.download('Artist', 'Song', '.mp3', f.a);
  assert.equal(result.status, 'already downloaded'); assert.equal(result.path, existing);
  assert.equal(fs.readFileSync(existing, 'utf8'), 'a different encoding');
  const history = new DownloadHistory(f.historyFile);
  assert.equal(history.reuse('track', '.mp3', f.a, 'download', 'Artist', 'Song').status, 'already downloaded');
  assert.ok(new DownloadHistory(f.historyFile).find('track', '.mp3', f.a).here);
});

test('other audio formats in the correct folder count as existing; empty files and partials do not', async () => {
  const f = fixture(); const history = new DownloadHistory(f.historyFile);
  const flac = path.join(f.a, 'Artist - Song.flac'); fs.writeFileSync(flac, 'local flac fixture');
  assert.equal(history.reuse('track', '.mp3', f.a, 'copy', 'Artist', 'Song').path, flac);
  const empty = path.join(f.b, 'Artist - Song.mp3'); fs.writeFileSync(empty, '');
  fs.writeFileSync(path.join(f.b, '.Artist - Song.mp3.fixture.partial'), 'partial');
  assert.equal(history.find('other-track', '.mp3', f.b, 'Artist', 'Song'), null);
  await assert.rejects(fakeSlsk(f.b, 'existing').download('Artist', 'Song', '.mp3', f.b), /empty or is not a song/);
  assert.equal(fs.statSync(empty).size, 0);
});

test('real download code reports byte progress and reserves 100 percent for verified completion', async () => {
  const f = fixture(); const progress = [];
  const result = await fakeSlsk(f.a, 'progress').download('Artist', 'Song', '.mp3', f.a, () => {}, value => progress.push(value));
  assert.equal(progress[0].state, 'searching');
  assert.ok(progress.some(value => value.state === 'downloading' && value.receivedBytes === 5 && value.percent > 0));
  assert.equal(progress.at(-1).state, 'verifying');
  assert.equal(progress.at(-1).receivedBytes, Buffer.byteLength('complete fixture'));
  assert.ok(progress.every(value => value.percent === null || value.percent < 100));
  assert.equal(result.status, 'downloaded');
});
