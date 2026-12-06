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
const nativeQueries = process.env.SPOTIFYSEEK_SEARCH_DECISIONS === 'native' || process.argv.includes('--native-queries');
const longBatch = process.argv.includes('--long-batch');
if (nativeQueries && path.resolve(require('node:os').homedir()) !== fixtureRoot) {
  throw new Error('Native transfer fixtures require an isolated home directory.');
}
const transferJournal = new TransferJournal(stateFile('active-transfers.json'));
transferJournal.recover();
const server = new Server({
  downloadSettings: settings,
  nativeSearchDecisions: nativeQueries,
  soulseekClient: holdTransfer || nativeQueries
    ? new SoulseekWorkerClient('fixture', 'fixture', {
      workerFile: path.join(__dirname, nativeQueries ? 'fake-query-worker.cjs' : 'fake-song-worker.cjs'),
      searchRequestTimeoutMs: nativeQueries && !longBatch ? 2500 : 150000,
      workerData: nativeQueries ? {
        nativeSearchDecisions: true,
        holdAfterTransfer: holdTransfer && !longBatch,
        longBatch,
        concurrencyLog: path.join(fixtureRoot, 'transfer-concurrency.jsonl'),
        queryLog: path.join(fixtureRoot, 'queries.jsonl'),
        transferLog: path.join(fixtureRoot, 'transfers.jsonl')
      } : undefined,
      transferJournal
    })
    : { close: async () => {} }
});
if (nativeQueries && longBatch) {
  const poll = server.slsk.nativeDecisions.bind(server.slsk);
  let peak = 0;
  server.slsk.nativeDecisions = progress => {
    const inbox = poll(progress);
    if (inbox.requests.length > peak) {
      peak = inbox.requests.length;
      fs.writeFileSync(path.join(fixtureRoot, 'decision-peak.txt'), String(peak));
    }
    return inbox;
  };
}
if (holdTransfer) fs.writeFileSync(path.join(fixtureRoot, 'fixture-worker.pid'), String(process.pid));
server.serveExpress(undefined, readWorkerPipeSession(process.env));
attachShutdownControl(process.stdin, {
  async shutdown() {
    await server.shutdown();
    if (holdTransfer) fs.writeFileSync(path.join(fixtureRoot, 'fixture-shutdown.txt'), server.status.jobs[0]?.state ?? 'no job');
  }
});
