const { parentPort, workerData } = require('node:worker_threads');
const fs = require('node:fs');
const path = require('node:path');
const { TrackSearch } = require('../../track-search');
const { SearchPacer } = require('../../search-pacer');
const { downloadSong } = require('../../download-session');

const slskPath = require.resolve('../../slsk');
const fixture = (file, duration) => ({ user: 'fixture peer', file, size: 48, duration, bitrate: 320, slots: true, speed: 500 });

class FakeSlsk {
  constructor(_username, _password, { onNetworkPause }) {
    const pacer = new SearchPacer({ intervalMs: 50 });
    let active = 0;
    const logConcurrency = count => {
      if (workerData.longBatch) fs.appendFileSync(workerData.concurrencyLog, `${count}\n`);
    };
    this.client = {
      download: ({ file, path: temporary }, complete, stream) => {
        fs.appendFileSync(workerData.transferLog, JSON.stringify({ user: file.user, file: file.file }) + '\n');
        logConcurrency(++active);
        setTimeout(() => {
          logConcurrency(--active);
          if (file.user === 'unavailable fixture peer') return complete(new Error('User not exist'));
          const fixtureNumber = workerData.longBatch ? Number(/Fixture (\d+) - Song/.exec(file.file)[1]) : 37;
          const content = Buffer.alloc(file.size, fixtureNumber % 256);
          fs.writeFileSync(temporary, content, { flag: 'wx' });
          stream.push(content);
          if (workerData.holdAfterTransfer) pacer.pause(Date.now() + 60000, 'Synthetic restriction during window-close test');
          complete(null);
        }, workerData.longBatch ? 1500 : 0);
      },
      search: ({ req }, complete) => {
        fs.appendFileSync(workerData.queryLog, JSON.stringify(req) + '\n');
        let results = [];
        const sequence = workerData.longBatch && /^Fixture (\d+) Song$/.exec(req);
        if (sequence) results = [fixture(`Library\\Fixture ${sequence[1]} - Song.mp3`, 180)];
        if (req === 'luco superstar') results = [
          { ...fixture('LUCO - Superstar.mp3', 210), user: 'unavailable fixture peer', speed: 600 },
          fixture('Library\\LUCO - Superstar.mp3', 210)
        ];
        if (req === 'Massive Attack Teardrop') results = [fixture('Massive Attack - Teardropx.mp3')];
        if (req === 'Fixture retry Recovered song') results = [fixture('Fixture retry - Recovered song.mp3', 180)];
        if (req === 'Fixture reconnect Survival test') {
          this.client = null;
          onNetworkPause({ until: Date.now() + 20000, reason: 'Synthetic reconnect window', kind: 'connection', reconnect: false });
          parentPort.postMessage({ type: 'heartbeat', ready: false });
        }
        if (req === 'fixture restrict') {
          pacer.pause(Date.now() + 30000, 'Synthetic restriction');
          const allow = setInterval(() => {
            if (!fs.existsSync(path.join(path.dirname(workerData.queryLog), 'resume-queries'))) return;
            clearInterval(allow);
            pacer.pausedUntil = 0;
            this.searcher.drain();
          }, 15).unref();
        }
        setTimeout(() => complete(null, results), 15);
      }
    };
    this.searcher = new TrackSearch(this.client, { pacer });
    this.busy = new Set();
    this.pagedAttempts = new Set();
  }

  async download(artist, title, preference, directory, onTemporaryFile, onProgress, existingAction, options) {
    if (artist === 'Fixture paged') {
      const repeated = this.pagedAttempts.has(title);
      this.pagedAttempts.add(title);
      fs.appendFileSync(path.join(path.dirname(workerData.queryLog), 'retry-page-attempts.jsonl'), JSON.stringify(title) + '\n');
      throw Object.assign(new Error('Synthetic paged failure.'), { code: repeated ? 'NOT_FOUND' : 'SEARCH_INCOMPLETE' });
    }
    if (artist === 'Fixture retry' && title === 'Recovered song' && !this.failedFirstPass) {
      this.failedFirstPass = true;
      throw Object.assign(new Error('Synthetic first-pass search was interrupted.'), { code: 'SEARCH_INCOMPLETE' });
    }
    if (options.findMatch)
      return downloadSong({ client: this.client, searcher: { pacedQueues: true, find: options.findMatch },
        busy: this.busy, artist, title, preference, directory, onTemporaryFile, onProgress, existingAction, options });
    const { signal } = options;
    return new Promise((resolve, reject) => {
      const abort = () => reject(Object.assign(new Error('Cancelled fixture transfer.'), { code: 'CANCELLED' }));
      if (signal.aborted) abort();
      else signal.addEventListener('abort', abort, { once: true });
    });
  }
}

require.cache[slskPath] = { id: slskPath, filename: slskPath, loaded: true, exports: FakeSlsk };
require('../../soulseek-worker');
