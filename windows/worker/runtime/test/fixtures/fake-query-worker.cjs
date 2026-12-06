const { workerData } = require('node:worker_threads');
const fs = require('node:fs');
const path = require('node:path');
const { TrackSearch } = require('../../track-search');
const { SearchPacer } = require('../../search-pacer');

const slskPath = require.resolve('../../slsk');
const fixture = (file, duration) => ({ user: 'fixture peer', file, size: 4500000, duration, bitrate: 320, slots: true, speed: 500 });

class FakeSlsk {
  constructor() {
    const pacer = new SearchPacer({ intervalMs: 50 });
    this.client = { search: ({ req }, complete) => {
      fs.appendFileSync(workerData.queryLog, JSON.stringify(req) + '\n');
      let results = [];
      if (req === 'luco superstar') results = [fixture('LUCO - Superstar.mp3', 210)];
      if (req === 'Massive Attack Teardrop') results = [fixture('Massive Attack - Teardropx.mp3')];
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
    } };
    this.searcher = new TrackSearch(this.client, { pacer });
  }

  async download(artist, title, format, directory, onTemporary, onProgress, existingAction, { signal }) {
    return new Promise((resolve, reject) => {
      const abort = () => reject(Object.assign(new Error('Cancelled fixture transfer.'), { code: 'CANCELLED' }));
      if (signal.aborted) abort();
      else signal.addEventListener('abort', abort, { once: true });
    });
  }
}

require.cache[slskPath] = { id: slskPath, filename: slskPath, loaded: true, exports: FakeSlsk };
require('../../soulseek-worker');
