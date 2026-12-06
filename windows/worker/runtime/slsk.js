

const fs = require("fs");
const { likedSongsDirectory } = require("./download-paths");

const { installServerSignals } = require('./soulseek-server-signals');
const signals = installServerSignals();
const slsk = require("slsk-client");
const { sharedFolders } = require("./upload-status");
const { TrackSearch } = require('./track-search');
const { SearchPacer, policyFile } = require('./search-pacer');





class Slsk {
  constructor(username, pw, { pacing, reconnectDelayMs = 30000, onNetworkPause = () => {} } = {}) {
    fs.mkdirSync(likedSongsDirectory, { recursive: true });
    if (!username || !pw) {
      console.log(
        `Set username and password first. See the README for further information.`
      );
      return;
    } else {
      this.pacer = new SearchPacer({ filename: policyFile, ...pacing });
      const pause = (until, reason, reconnect, kind) => {
        this.pacer.pause(until, reason);
        if (this.searcher) { this.searcher.connected = false; this.searcher.drain(); }
        onNetworkPause({ until: this.pacer.pausedUntil, reason: this.pacer.pauseReason, reconnect, kind });
      };
      signals.on('restriction', signal => pause(signal.until, signal.reason, true, 'restriction'));
      let lost = false;
      const disconnected = () => {
        if (lost) return; lost = true;
        pause(Date.now() + reconnectDelayMs, 'The Soulseek connection was lost. Waiting before reconnecting.', true, 'connection');
      };
      signals.on('disconnected', disconnected);
      const connect = () => slsk.connect(
        {
          user: username,
          pass: pw,
          sharedFolders,
        },
        (err, client) => {
          if (err) { console.error(`Error connecting to Soulseek: ${err.message || 'Connection failed'}`); disconnected(); }
          else { this.client = client; this.searcher = new TrackSearch(client, { pacer: this.pacer }); }
        }
      );
      if (this.pacer.pausedUntil > Date.now()) {
        onNetworkPause({ until: this.pacer.pausedUntil, reason: this.pacer.pauseReason, reconnect: false });
        this.connectTimer = setTimeout(connect, this.pacer.pausedUntil - Date.now());
      } else connect();
    }
  }

  async download(artist, title, preference, directory, onTemporaryFile, onProgress, existingAction, options) {
    if (!this.activeSources) this.activeSources = new Set();
    const searcher = options?.findMatch ? { pacedQueues: true, find: options.findMatch } : this.searcher;
    return require('./download-session').downloadSong({ client: this.client, searcher, busy: this.activeSources,
      artist, title, preference, directory, onTemporaryFile, onProgress, existingAction, options });
  }

}

module.exports = Slsk;
