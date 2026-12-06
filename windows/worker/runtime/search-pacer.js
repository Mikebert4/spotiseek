const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');

const policyFile = path.join(os.homedir(), 'AppData', 'Local', 'SpotifySeek', 'search-policy.json');
class SearchPacer {
  constructor({ intervalMs = 8000, filename = null, now = Date.now } = {}) {
    this.intervalMs = intervalMs; this.filename = filename; this.now = now;
    this.nextStartAt = 0; this.pausedUntil = 0; this.pauseReason = '';
    if (filename && fs.existsSync(filename)) {
      const data = JSON.parse(fs.readFileSync(filename, 'utf8'));
      if (data.version !== 1 || ![data.nextStartAt, data.pausedUntil].every(value => Number.isSafeInteger(value) && value >= 0)) {
        throw new Error('The saved search pacing state is unreadable. Keep search-policy.json for recovery.');
      }
      this.nextStartAt = data.nextStartAt; this.pausedUntil = data.pausedUntil; this.pauseReason = data.pauseReason || '';
    }
    // Restarting the app must not permit another immediate burst.
    if (filename) this.nextStartAt = Math.max(this.nextStartAt, now() + intervalMs);
  }
  save() {
    if (!this.filename) return;
    fs.mkdirSync(path.dirname(this.filename), { recursive: true });
    const temporary = `${this.filename}.${crypto.randomUUID()}.tmp`;
    try {
      fs.writeFileSync(temporary, JSON.stringify({ version: 1, nextStartAt: this.nextStartAt, pausedUntil: this.pausedUntil, pauseReason: this.pauseReason }));
      fs.renameSync(temporary, this.filename);
    } finally { try { fs.unlinkSync(temporary); } catch (_) {} }
  }
  waitMs() { return Math.max(0, this.nextStartAt - this.now(), this.pausedUntil - this.now()); }
  reserve() {
    if (this.waitMs() > 0) return false;
    this.nextStartAt = this.now() + this.intervalMs;
    this.save(); // Fail closed: a failed save must not send an unrecorded query.
    return true;
  }
  pause(until, reason) {
    if (until <= this.pausedUntil) return;
    this.pausedUntil = Math.ceil(until); this.pauseReason = reason; this.save();
  }
  snapshot() {
    return { intervalMs: this.intervalMs, nextStartAt: Math.max(this.nextStartAt, this.pausedUntil),
      pausedUntil: this.pausedUntil > this.now() ? this.pausedUntil : null,
      pauseReason: this.pausedUntil > this.now() ? this.pauseReason : '' };
  }
}
module.exports = { SearchPacer, policyFile };
