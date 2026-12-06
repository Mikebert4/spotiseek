const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { resolveStateRoot } = require('../state-paths');

test('supervised startup requires an explicit absolute state root', () => {
  assert.throws(() => resolveStateRoot({ SPOTIFYSEEK_SUPERVISED: '1' }), /absolute data directory/);
  assert.throws(() => resolveStateRoot({ SPOTIFYSEEK_DATA_ROOT: 'relative' }), /absolute data directory/);
  assert.equal(resolveStateRoot({}), path.join(os.homedir(), 'AppData', 'Local', 'SpotifySeek'));
});

test('the bundled worker cannot launch a standalone server', () => {
  const worker = spawnSync(process.execPath, [require.resolve('../index.js')], {
    env: { ...process.env, SPOTIFYSEEK_SUPERVISED: '0' },
    encoding: 'utf8', timeout: 3000
  });
  assert.equal(worker.status, 1);
  assert.match(worker.stderr, /Start SpotifySeek from the native Windows app/);
});

test('all default worker stores, including search pacing, use the native app state root', () => {
  const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-state-root-'));
  const oldValue = process.env.SPOTIFYSEEK_DATA_ROOT;
  process.env.SPOTIFYSEEK_DATA_ROOT = fixture;
  try {
    const { DownloadHistory } = require('../download-history');
    const { DownloadSettings } = require('../download-settings');
    const { MatchMemory } = require('../match-memory');
    const { SkippedSongs } = require('../skipped-songs');
    const { policyFile } = require('../search-pacer');
    assert.equal(new DownloadHistory().filename, path.join(fixture, 'download-history.json'));
    assert.equal(new DownloadSettings().filename, path.join(fixture, 'download-settings.json'));
    assert.equal(new MatchMemory().filename, path.join(fixture, 'track-matches.json'));
    assert.equal(new SkippedSongs().filename, path.join(fixture, 'skipped-songs.json'));
    assert.equal(policyFile, path.join(fixture, 'search-policy.json'));
    assert.deepEqual(fs.readdirSync(fixture), []);
  } finally {
    if (oldValue === undefined) delete process.env.SPOTIFYSEEK_DATA_ROOT;
    else process.env.SPOTIFYSEEK_DATA_ROOT = oldValue;
    fs.rmdirSync(fixture);
  }
});
