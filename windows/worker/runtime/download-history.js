const fs = require("fs");
const path = require("path");
const os = require("os");
const crypto = require("crypto");
const { safePathPart } = require("./download-paths");

function isNonEmptyFile(filename) {
  try { const stat = fs.statSync(filename); return stat.isFile() && stat.size > 0; }
  catch (_) { return false; }
}

function existingSongFile(directory, artist, title, preference) {
  if (!artist || !title) return null;
  const extensions = [...new Set([preference, ".mp3", ".flac", ".m4a", ".aiff"])].filter(value => [".mp3", ".flac", ".m4a", ".aiff"].includes(value));
  const name = safePathPart(`${artist} - ${title}`);
  for (const extension of extensions) {
    const filename = path.join(directory, name + extension);
    if (isNonEmptyFile(filename)) return filename;
  }
  return null;
}

function sameFileContents(first, second) {
  const a = fs.statSync(first);
  const b = fs.statSync(second);
  if (a.size !== b.size) return false;
  const digest = file => crypto.createHash("sha256").update(fs.readFileSync(file)).digest("hex");
  return digest(first) === digest(second);
}

class DownloadHistory {
  constructor(filename = path.join(os.homedir(), "AppData", "Local", "SpotifySeek", "download-history.json")) {
    this.filename = filename;
    this.pending = new Map();
    this.data = { version: 1, tracks: {} };
    if (fs.existsSync(filename)) {
      const data = JSON.parse(fs.readFileSync(filename, "utf8"));
      if (data.version !== 1 || !data.tracks || typeof data.tracks !== "object") {
        throw new Error("The download history is not readable. Keep the file and check it before restarting.");
      }
      this.data = data;
    }
  }

  key(uri, preference) { return `${uri}|${preference}`; }

  async withTrack(uri, preference, action) {
    const key = this.key(uri, preference);
    const previous = this.pending.get(key) || Promise.resolve();
    let release;
    const current = new Promise(resolve => { release = resolve; });
    this.pending.set(key, current);
    await previous.catch(() => {});
    try { return await action(); }
    finally {
      release();
      if (this.pending.get(key) === current) this.pending.delete(key);
    }
  }

  valid(record) {
    try {
      const stat = fs.statSync(record.path);
      return stat.isFile() && stat.size > 0 && stat.size === record.size && stat.mtimeMs === record.mtimeMs;
    } catch (_) { return false; }
  }

  record(uri, preference, filename, metadata = {}) {
    metadata = Object.fromEntries(Object.entries(metadata).filter(([, value]) => value !== undefined));
    const stat = fs.statSync(filename);
    if (!stat.isFile() || !stat.size) throw new Error("An empty or missing file cannot be recorded as complete.");
    const key = this.key(uri, preference);
    const previous = (this.data.tracks[key] || []).find(item => item.path === filename);
    const records = (this.data.tracks[key] || []).filter(item => item.path !== filename);
    records.push({ ...previous, ...metadata, path: filename, size: stat.size, mtimeMs: stat.mtimeMs, completedAt: new Date().toISOString(), rejected: false });
    this.data.tracks[key] = records;
    fs.mkdirSync(path.dirname(this.filename), { recursive: true });
    const temporary = this.filename + ".tmp";
    fs.writeFileSync(temporary, JSON.stringify(this.data, null, 2));
    fs.renameSync(temporary, this.filename);
  }

  find(uri, preference, directory, artist, title) {
    const records = this.data.tracks[this.key(uri, preference)] || [];
    const blocked = record => record && (record.rejected || (record.source && this.matchMemory &&
      this.matchMemory.feedback(uri).rejected.some(item => item.key === require('./track-match').sourceKey(record.source) || item.signature === require('./track-match').signature(record.source))));
    const sameDirectory = records.find(item => path.resolve(path.dirname(item.path)) === path.resolve(directory) && isNonEmptyFile(item.path));
    const existing = sameDirectory ? sameDirectory.path : existingSongFile(directory, artist, title, preference);
    if (existing) {
      const record = records.find(item => item.path === existing);
      return { ...record, path: existing, here: true, rejected: !!(blocked(record) && this.valid(record)) };
    }
    const source = records.find(item => !blocked(item) && this.valid(item));
    return source ? { ...source, here: false } : null;
  }

  reuse(uri, preference, directory, existingAction = "copy", artist, title) {
    const source = this.find(uri, preference, directory, artist, title);
    if (!source) return null;
    if (source.rejected) throw Object.assign(new Error('A previously rejected version is in this folder. Use Wrong version to preserve it and try another source.'), { code: 'WRONG_VERSION_PRESENT' });
    if (source.here) { this.record(uri, preference, source.path); return { path: source.path, status: "already downloaded" }; }
    if (existingAction === "download") return null;
    if (existingAction === "skip") return { path: source.path, status: "exists in another playlist" };
    const destination = path.join(directory, path.basename(source.path));
    if (fs.existsSync(destination)) {
      if (!isNonEmptyFile(destination)) throw new Error("The destination is empty or is not a song file. It has been kept unchanged.");
      this.record(uri, preference, destination);
      return { path: destination, status: "already downloaded" };
    } else {
      fs.copyFileSync(source.path, destination, fs.constants.COPYFILE_EXCL);
    }
    this.record(uri, preference, destination, { source: source.source, match: source.match });
    return { path: destination, status: "copied existing download" };
  }
}

module.exports = { DownloadHistory, sameFileContents, existingSongFile, isNonEmptyFile };
