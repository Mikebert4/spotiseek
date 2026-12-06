const os = require("os");
const path = require("path");
const fs = require("fs");
const { ServerStatus } = require("./server-status");
const { readWorkerPipeSession } = require("./worker-pipe");
const { resolveStateRoot } = require("./state-paths");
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

let server = new Server({ status });
server.serveExpress(undefined, pipeSession);
attachShutdownControl(process.stdin, server);
