// Child process for the cross-runtime .NET integration test. It never uses real services.
const path = require('node:path');
const Server = require('../../server');
const { DownloadHistory } = require('../../download-history');
const { DownloadSettings } = require('../../download-settings');
const { SkippedSongs } = require('../../skipped-songs');
const { MatchMemory } = require('../../match-memory');
const { readWorkerPipeSession } = require('../../worker-pipe');
const { attachShutdownControl } = require('../../supervised-control');

const fixtureRoot = process.env.SPOTIFYSEEK_PIPE_FIXTURE_ROOT;
if (!fixtureRoot || !path.isAbsolute(fixtureRoot)) throw new Error('Missing synthetic data directory.');
const settings = new DownloadSettings(path.join(fixtureRoot, 'settings.json'));
settings.update({ parentFolder: fixtureRoot, parallelDownloads: 7 });
const server = new Server({
  downloadSettings: settings,
  downloadHistory: new DownloadHistory(path.join(fixtureRoot, 'history.json')),
  skippedSongs: new SkippedSongs(path.join(fixtureRoot, 'skips.json')),
  matchMemory: new MatchMemory(path.join(fixtureRoot, 'matches.json')),
  soulseekClient: { close: async () => {} }
});
server.serveExpress(undefined, readWorkerPipeSession(process.env));
attachShutdownControl(process.stdin, server);
