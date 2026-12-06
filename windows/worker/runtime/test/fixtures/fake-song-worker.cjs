const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const slskPath = require.resolve('../../slsk');
class FakeSlsk {
  constructor() { this.client = {}; }
  async download(artist, title, preference, directory, onTemporary, onProgress, existingAction, options = {}) {
    onProgress({ state: 'searching', percent: null });
    await new Promise(resolve => setTimeout(resolve, 25));
    if (artist === 'Not found') { const error = new Error('No matching source found.'); error.code = 'NOT_FOUND'; throw error; }
    const temporary = path.join(directory, `.Song.mp3.${crypto.randomUUID()}.partial`);
    await onTemporary(temporary);
    fs.writeFileSync(temporary, 'partial');
    onProgress({ state: 'downloading', percent: 42, receivedBytes: 42, totalBytes: 100 });
    if (artist === 'Hold' || artist === 'Next hold') await new Promise((resolve, reject) => {
      const abort = () => { try { fs.unlinkSync(temporary); } catch (_) {} reject(Object.assign(new Error('Cancelled'), { code: 'CANCELLED' })); };
      if (options.signal.aborted) abort(); else options.signal.addEventListener('abort', abort, { once: true });
    });
    await new Promise(resolve => setTimeout(resolve, 60));
    onProgress({ state: 'verifying', percent: 99 });
    const destination = path.join(directory, `${artist} - ${title}${preference}`);
    fs.writeFileSync(destination, `complete simulated song ${existingAction}`);
    fs.unlinkSync(temporary);
    return { path: destination, status: 'downloaded' };
  }
}
require.cache[slskPath] = { id: slskPath, filename: slskPath, loaded: true, exports: FakeSlsk };
require('../../soulseek-worker');
