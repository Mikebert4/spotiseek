const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');

class SkippedSongs {
  constructor(filename = path.join(os.homedir(), 'AppData', 'Local', 'SpotifySeek', 'skipped-songs.json')) {
    this.filename = filename;
    this.data = { version: 1, revision: 0, tracks: [] };
    if (fs.existsSync(filename)) {
      const data = JSON.parse(fs.readFileSync(filename, 'utf8'));
      if (data.version !== 1 || !Number.isSafeInteger(data.revision) || !Array.isArray(data.tracks) ||
          !data.tracks.every(track => track && typeof track.uri === 'string' && typeof track.artist === 'string' && typeof track.title === 'string')) {
        throw new Error('The skipped songs file is unreadable. Keep it for recovery before restarting.');
      }
      this.data = data;
    }
  }
  has(uri) { return this.data.tracks.some(track => track.uri === uri); }
  snapshot() { return { revision: this.data.revision, tracks: this.data.tracks.map(track => ({ ...track })) }; }
  set({ uri, artist, title, skipped }) {
    if (typeof skipped !== 'boolean' || ![uri, artist, title].every(value => typeof value === 'string' && value.trim() && value.length <= 1000)) {
      const error = new Error('Choose a song with a Spotify reference, artist, title and skip choice.');
      error.code = 'INVALID_TRACK'; throw error;
    }
    if (this.has(uri) === skipped) return this.snapshot();
    const tracks = this.data.tracks.filter(track => track.uri !== uri);
    if (skipped) tracks.push({ uri, artist, title, skippedAt: new Date().toISOString() });
    const data = { version: 1, revision: Math.max(Date.now(), this.data.revision + 1), tracks };
    fs.mkdirSync(path.dirname(this.filename), { recursive: true });
    const temporary = `${this.filename}.${crypto.randomUUID()}.tmp`;
    try {
      fs.writeFileSync(temporary, JSON.stringify(data, null, 2));
      fs.renameSync(temporary, this.filename);
      this.data = data;
    } finally { try { fs.unlinkSync(temporary); } catch (_) {} }
    return this.snapshot();
  }
}
module.exports = { SkippedSongs };
