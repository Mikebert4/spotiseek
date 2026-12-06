const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { TransferBudget } = require('../../transfer-budget');
const slskPath = require.resolve('../../slsk');
class FakeSlsk {
  constructor() { this.client = {}; }
  async download(artist, title, preference, directory, onTemporary, onProgress, existingAction, options) {
    if (options.signal.aborted) throw Object.assign(new Error('Cancelled'), { code: 'CANCELLED' });
    onProgress({ state: 'searching', percent: null });
    const temporary = path.join(directory, `.Song.mp3.${crypto.randomUUID()}.partial`);
    await onTemporary(temporary);
    if (options.signal.aborted) throw Object.assign(new Error('Cancelled'), { code: 'CANCELLED' });
    fs.writeFileSync(temporary, 'simulated partial');
    return new Promise((resolve, reject) => {
      let bytes = 0, ended = false, interval, elapsed = 0;
      const budget = new TransferBudget({ ...options.timing, now: () => elapsed });
      const completeAfter = /-(\d+)$/.test(artist) ? Number(artist.match(/-(\d+)$/)[1]) : Infinity;
      const abort = () => finish(Object.assign(new Error('Cancelled'), { code: 'CANCELLED' }));
      const finish = error => {
        if (ended) return; ended = true; clearInterval(interval); options.signal.removeEventListener('abort', abort);
        try { fs.unlinkSync(temporary); } catch (_) {}
        if (error) { reject(error); return; }
        const filename = path.join(directory, `${artist} - ${title}${preference}`);
        fs.writeFileSync(filename, 'completed simulated song'); resolve({ path: filename, status: 'downloaded' });
      };
      const report = () => {
        if (ended) return;
        const timing = budget.snapshot();
        if (timing.error) { finish(timing.error); return; }
        onProgress({ state: 'downloading', percent: Math.min(90, bytes), receivedBytes: bytes, totalBytes: 100, extended: timing.extended, finishing: timing.finishing, elapsedMs: Math.floor(timing.ageMs) });
        if (timing.ageMs >= completeAfter) finish();
      };
      options.onBudget(budget, report);
      options.signal.addEventListener('abort', abort, { once: true });
      interval = setInterval(() => { elapsed += 10; if (!artist.startsWith('stalled') || !bytes) { bytes++; budget.progress(bytes); } report(); }, 10);
      report();
    });
  }
}
require.cache[slskPath] = { id: slskPath, filename: slskPath, loaded: true, exports: FakeSlsk };
require('../../soulseek-worker');
