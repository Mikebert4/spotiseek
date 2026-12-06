const os = require("os");
const path = require("path");
const fs = require("fs");
const { ServerStatus } = require("./server-status");
const { readWorkerPipeSession } = require("./worker-pipe");
const { resolveStateRoot, stateFile } = require("./state-paths");
const { TransferJournal } = require("./transfer-journal");
const { DownloadSettings } = require("./download-settings");
if (process.env.SPOTIFYSEEK_SUPERVISED !== "1") throw new Error("Start SpotifySeek from the native Windows app.");
const pipeSession = readWorkerPipeSession(process.env);
resolveStateRoot();
const status = new ServerStatus();
status.addSecret(process.env.SPOTIFYSEEK_PIPE_KEY);
status.captureConsole();
const Server = require("./server");
const { attachShutdownControl } = require("./supervised-control");

// slsk-client assumes the existence of /tmp/slsk directory, so need to create it if not already there.
try {
  fs.mkdirSync(path.join(os.homedir(), "tmp/slsk"), { recursive: true });
} catch (err) {
  if (err.code !== "EEXIST") throw err;
}

const transferJournal = new TransferJournal(stateFile('active-transfers.json'));
const recovery = transferJournal.recover();
if (recovery.removed) status.log('info', `Removed ${recovery.removed} interrupted SpotifySeek transfer file(s).`);
if (recovery.pending) status.log('warn', 'Some interrupted transfer files could not be recovered safely and were kept.');
const musicFolder = process.env.SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER ?? path.join(os.homedir(), 'Music');
const downloadSettings = new DownloadSettings(undefined, musicFolder);
const server = new Server({ status, transferJournal, downloadSettings, nativeSearchDecisions: process.env.SPOTIFYSEEK_SEARCH_DECISIONS === 'native' });
server.serveExpress(undefined, pipeSession);
attachShutdownControl(process.stdin, server);
