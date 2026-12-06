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
const connectionSetup = process.argv.includes('--connection-setup');
if (connectionSetup) {
  if (!['fixture-user', 'fixture-updated'].includes(process.env.SLSK_USER) || process.env.SLSK_PW !== 'fixture-password' ||
      'SPOTIFY_CLIENT_ID' in process.env || 'SPOTIFY_CLIENT_SECRET' in process.env) {
    throw new Error('Synthetic worker received an unexpected connection environment.');
  }
  fs.writeFileSync(path.join(fixtureRoot, 'fixture-worker-settings.txt'),
    process.env.SLSK_USER === 'fixture-updated' ? 'updated' : 'original');
}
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
if (holdTransfer || connectionSetup) fs.writeFileSync(path.join(fixtureRoot, 'fixture-worker.pid'), String(process.pid));
const listener = server.serveExpress(undefined, readWorkerPipeSession(process.env));
if (nativeQueries && !holdTransfer) {
  const sendJson = require('express').response.json;
  let dropped = false;
  listener.prependListener('request', (req, res) => {
    if (req.url !== '/native-decisions/poll') return;
    res.json = function (value) {
      const submittedFirstPage = req.body?.retryPlans?.some(plan => plan.from === 0 && plan.indices.length === 256);
      if (!dropped && submittedFirstPage && value.retryPages?.some(page => page.from === 256)) {
        dropped = true;
        fs.writeFileSync(path.join(fixtureRoot, 'retry-page-reply-dropped.txt'), 'committed');
        return this.destroy();
      }
      return sendJson.call(this, value);
    };
  });
}
attachShutdownControl(process.stdin, {
  async shutdown() {
    await server.shutdown();
    if (holdTransfer || connectionSetup) fs.writeFileSync(path.join(fixtureRoot, 'fixture-shutdown.txt'), server.status.jobs[0]?.state ?? 'no job');
  }
});
