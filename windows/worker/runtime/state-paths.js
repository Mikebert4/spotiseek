const os = require('node:os');
const path = require('node:path');

function resolveStateRoot(env = process.env) {
  const root = env.SPOTIFYSEEK_DATA_ROOT;
  if (root !== undefined || env.SPOTIFYSEEK_SUPERVISED === '1') {
    if (!root || !path.isAbsolute(root)) throw new Error('The worker requires an absolute data directory.');
    return path.resolve(root);
  }
  return path.join(os.homedir(), 'AppData', 'Local', 'SpotifySeek');
}

function stateFile(name) {
  return path.join(resolveStateRoot(), name);
}

module.exports = { resolveStateRoot, stateFile };
