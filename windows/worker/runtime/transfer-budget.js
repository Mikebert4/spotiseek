const { performance } = require('node:perf_hooks');

class TransferBudget {
  constructor({ initialMs = 90000, maxMs = 240000, idleMs = 30000, graceMs = 30000, now = () => performance.now() } = {}) {
    this.initialMs = initialMs; this.maxMs = maxMs; this.idleMs = idleMs; this.graceMs = graceMs; this.now = now;
    this.started = now(); this.lastProgress = this.started; this.bytes = 0; this.graceDeadline = null;
    this.attemptStarted = this.started;
    this.pausedAt = null;
  }
  pauseForSearch() { if (this.graceDeadline !== null) return false; if (this.pausedAt === null) this.pausedAt = this.now(); return true; }
  resume() {
    if (this.pausedAt === null) return;
    const paused = this.now() - this.pausedAt;
    this.started += paused; this.attemptStarted += paused; this.lastProgress += paused; this.pausedAt = null;
  }
  beginAttempt() { this.attemptStarted = this.now(); this.lastProgress = this.attemptStarted; this.bytes = 0; }
  progress(bytes) {
    if (Number.isFinite(bytes) && bytes > this.bytes) { this.bytes = bytes; this.lastProgress = this.now(); }
  }
  grantFinalGrace() {
    if (this.pausedAt !== null || this.graceDeadline !== null || !this.bytes || this.now() - this.lastProgress >= this.idleMs) return false;
    this.graceDeadline = Math.min(this.started + this.maxMs + this.graceMs, this.now() + this.graceMs);
    return true;
  }
  snapshot() {
    const current = this.pausedAt === null ? this.now() : this.pausedAt;
    const age = current - this.started;
    let code, message;
    if (this.graceDeadline !== null && this.now() >= this.graceDeadline) { code = 'FINAL_WINDOW'; message = 'The final 30-second finishing window ended before the download completed.'; }
    else if (this.graceDeadline === null && age >= this.maxMs) { code = 'MAX_DURATION'; message = 'The download reached its four-minute limit.'; }
    else if (this.bytes && current - this.lastProgress >= this.idleMs) { code = 'STALLED'; message = 'The download stopped making progress for 30 seconds.'; }
    else if (!this.bytes && current - this.attemptStarted >= this.initialMs) { code = 'NO_PROGRESS'; message = 'The source did not start sending song data within 90 seconds.'; }
    return { ageMs: age, receivedBytes: this.bytes, extended: age >= this.initialMs && this.bytes > 0,
      finishing: this.graceDeadline !== null, error: code ? Object.assign(new Error(message), { code }) : null };
  }
}
module.exports = { TransferBudget };
