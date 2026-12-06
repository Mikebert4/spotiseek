const fs = require('node:fs');
const path = require('node:path');
const { stateFile } = require('./state-paths');
const crypto = require('node:crypto');
const { sourceKey, signature } = require('./track-match');
const digest = filename => new Promise((resolve, reject) => {
  const hash = crypto.createHash('sha256'); const stream = fs.createReadStream(filename);
  stream.on('data', chunk => hash.update(chunk)); stream.on('error', reject); stream.on('end', () => resolve(hash.digest('hex')));
});

class MatchMemory {
  constructor(filename = stateFile('track-matches.json')) {
    this.filename = filename;
    this.data = fs.existsSync(filename) ? JSON.parse(fs.readFileSync(filename, 'utf8')) : { version: 1, tracks: {}, reviews: [] };
    if (this.data.version !== 1 || !this.data.tracks || !Array.isArray(this.data.reviews)) throw new Error('Saved track reviews are unreadable. Keep the file for recovery.');
  }
  save() {
    fs.mkdirSync(path.dirname(this.filename), { recursive: true });
    const temporary = `${this.filename}.${crypto.randomUUID()}.tmp`;
    try { fs.writeFileSync(temporary, JSON.stringify(this.data, null, 2)); fs.renameSync(temporary, this.filename); }
    finally { try { fs.unlinkSync(temporary); } catch (_) {} }
  }
  feedback(uri) { return this.data.tracks[uri] || { rejected: [], accepted: [], hashes: [] }; }
  remember(uri, source, accepted, hash) {
    const current = this.feedback(uri), field = accepted ? 'accepted' : 'rejected';
    const item = source && { key: sourceKey(source), signature: signature(source), timestamp: new Date().toISOString() };
    const next = { ...current, [field]: item ? [...current[field].filter(old => old.key !== item.key), item] : current[field],
      hashes: hash ? [...new Set([...current.hashes, hash])] : current.hashes };
    const previous = this.data;
    this.data = { ...previous, tracks: { ...previous.tracks, [uri]: next } };
    try { this.save(); } catch (error) { this.data = previous; throw error; }
  }
  addReview(context, candidates, replaceId) {
    const existing = this.data.reviews.find(item => item.track.uri === context.track.uri && item.preference === context.preference && item.directory === context.directory);
    if (existing && existing.id !== replaceId) return existing;
    const review = { ...context, id: crypto.randomUUID(), createdAt: new Date().toISOString(),
      candidates: candidates.slice(0, 3).map(item => ({ id: crypto.randomUUID(), source: item.source, score: item.score, reason: item.reason, query: item.query })) };
    const previous = this.data;
    this.data = { ...previous, reviews: existing
      ? previous.reviews.map(item => item.id === replaceId ? review : item)
      : [...previous.reviews, review] };
    try { this.save(); } catch (error) { this.data = previous; throw error; }
    return review;
  }
  removeReview(id) {
    const previous = this.data;
    this.data = { ...previous, reviews: previous.reviews.filter(item => item.id !== id) };
    try { this.save(); } catch (error) { this.data = previous; throw error; }
  }
  reviews() {
    return this.data.reviews.map(item => ({ id: item.id, uri: item.track.uri, artist: item.track.displayArtist || item.track.artist,
      title: item.track.displayTitle || item.track.title, playlistId: item.playlistId, playlistName: item.playlistName,
      preference: item.preference, directory: item.directory, createdAt: item.createdAt,
      candidates: item.candidates.map(candidate => ({ id: candidate.id, file: candidate.source.file, duration: candidate.source.duration || null,
        score: candidate.score, reason: candidate.reason })) }));
  }
}
module.exports = { MatchMemory, digest };
