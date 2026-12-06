const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');

const partialName = /^\..+\.[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\.partial$/i;

function isTemporaryDownload(filename) {
  return typeof filename === 'string' && path.isAbsolute(filename) &&
    path.normalize(filename) === filename && partialName.test(path.basename(filename));
}

function identifyDirectory(directory) {
  const canonical = fs.realpathSync.native(directory);
  const stat = fs.statSync(canonical, { bigint: true });
  return { directory: canonical, directoryId: stat.dev + ':' + stat.ino };
}

class TransferJournal {
  constructor(filename) {
    this.filename = filename;
    this.entries = [];
    let raw;
    try { raw = fs.readFileSync(filename, 'utf8'); }
    catch (error) { if (error.code === 'ENOENT') return; throw error; }
    const stored = JSON.parse(raw);
    if (stored.version !== 1 || !Array.isArray(stored.entries) ||
        !stored.entries.every(entry => entry && isTemporaryDownload(entry.filename) &&
          typeof entry.directory === 'string' && path.isAbsolute(entry.directory) &&
          typeof entry.directoryId === 'string' && /^\d+:\d+$/.test(entry.directoryId)))
      throw new Error('Interrupted transfer records are unreadable. Keep the records for recovery.');
    this.entries = stored.entries;
  }

  save(entries) {
    const staging = this.filename + '.' + randomUUID() + '.tmp';
    try {
      fs.writeFileSync(staging, JSON.stringify({ version: 1, entries }), { flag: 'wx' });
      fs.renameSync(staging, this.filename);
      this.entries = entries;
    } finally {
      try { fs.unlinkSync(staging); } catch (_) {}
    }
  }

  record(filename) {
    if (!isTemporaryDownload(filename)) throw new Error('The transfer did not provide a valid temporary path.');
    const location = identifyDirectory(path.dirname(filename));
    this.save([...this.entries.filter(entry => entry.filename !== filename), { filename, ...location }]);
  }

  forgetIfMissing(filename) {
    if (!this.entries.some(entry => entry.filename === filename)) return;
    try { fs.lstatSync(filename); }
    catch (error) {
      if (error.code === 'ENOENT') this.save(this.entries.filter(entry => entry.filename !== filename));
      else throw error;
    }
  }

  recover() {
    let removed = 0;
    const remaining = [];
    for (const entry of this.entries) {
      try {
        // The folder may be temporarily offline, replaced, or redirected since the crash.
        const current = identifyDirectory(path.dirname(entry.filename));
        if (current.directory !== entry.directory || current.directoryId !== entry.directoryId) {
          remaining.push(entry);
          continue;
        }
      } catch (_) {
        remaining.push(entry);
        continue;
      }
      try {
        const filename = path.join(entry.directory, path.basename(entry.filename));
        const file = fs.lstatSync(filename);
        if (!file.isFile() || file.nlink !== 1) {
          remaining.push(entry);
          continue;
        }
        fs.unlinkSync(filename);
        removed++;
      } catch (error) {
        if (error.code !== 'ENOENT') remaining.push(entry);
      }
    }
    if (remaining.length !== this.entries.length) this.save(remaining);
    return { removed, pending: remaining.length };
  }
}

module.exports = { TransferJournal };
