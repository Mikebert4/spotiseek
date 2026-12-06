const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const parent = fs.realpathSync(os.tmpdir());
const prefix = 'spotifyseek-test-profile-';
const profile = fs.mkdtempSync(path.join(parent, prefix));
try {
  const env = {
    ...process.env,
    HOME: profile,
    USERPROFILE: profile,
    APPDATA: path.join(profile, 'AppData', 'Roaming'),
    LOCALAPPDATA: path.join(profile, 'AppData', 'Local'),
    SPOTIFYSEEK_DATA_ROOT: path.join(profile, 'state')
  };
  for (const name of ['SPOTIFY_CLIENT_ID', 'SPOTIFY_CLIENT_SECRET', 'SLSK_USER', 'SLSK_PW',
    'SPOTIFYSEEK_SUPERVISED', 'SPOTIFYSEEK_SEARCH_DECISIONS', 'SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER', 'NODE_OPTIONS']) delete env[name];
  const result = spawnSync(process.execPath,
    ['--test', '--test-concurrency=1', ...process.argv.slice(2), 'test/*.test.cjs'],
    { cwd: path.resolve(__dirname, '..'), env, stdio: 'inherit' });
  if (result.error) throw result.error;
  process.exitCode = result.status ?? 1;
} finally {
  const resolved = fs.realpathSync(profile);
  if (path.dirname(resolved) === parent && path.basename(resolved).startsWith(prefix))
    fs.rmSync(resolved, { recursive: true });
}
