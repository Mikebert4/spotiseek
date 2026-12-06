// Child process for the cross-runtime .NET integration test. It never uses real services.
const fs = require('node:fs');
const path = require('node:path');
const Server = require('../../server');
const { DownloadSettings } = require('../../download-settings');
const { readWorkerPipeSession } = require('../../worker-pipe');
const { resolveStateRoot, stateFile } = require('../../state-paths');
const { TransferJournal } = require('../../transfer-journal');
const { attachShutdownControl } = require('../../supervised-control');
const { SoulseekWorkerClient } = require('../../soulseek-worker-client');

if (!process.env.SPOTIFYSEEK_DATA_ROOT) throw new Error('Missing synthetic data directory.');
const fixtureRoot = resolveStateRoot();
const settings = new DownloadSettings();
settings.update({ parentFolder: fixtureRoot, parallelDownloads: 7 });
const holdTransfer = process.argv.includes('--hold-transfer');
const transferJournal = new TransferJournal(stateFile('active-transfers.json'));
transferJournal.recover();
const server = new Server({
  downloadSettings: settings,
  soulseekClient: holdTransfer
    ? new SoulseekWorkerClient('fixture', 'fixture', { workerFile: path.join(__dirname, 'fake-song-worker.cjs'), transferJournal })
    : { close: async () => {} }
});
if (holdTransfer) fs.writeFileSync(path.join(fixtureRoot, 'fixture-worker.pid'), String(process.pid));
server.serveExpress(undefined, readWorkerPipeSession(process.env));
attachShutdownControl(process.stdin, {
  async shutdown() {
    await server.shutdown();
    if (holdTransfer) fs.writeFileSync(path.join(fixtureRoot, 'fixture-shutdown.txt'), server.status.jobs[0]?.state ?? 'no job');
  }
});
