const crypto = require("crypto");
const util = require("util");
const RETRYABLE_ERROR_CODES = new Set(['PEERS_BUSY', 'PEER_UNAVAILABLE', 'NO_ALTERNATIVE_PEER', 'PEER_ERROR', 'NO_PROGRESS', 'STALLED', 'REQUEST_TIMEOUT', 'MAX_DURATION', 'FINAL_WINDOW', 'SEARCH_INCOMPLETE', 'SEARCH_QUEUE_TIMEOUT']);
const isRetryableErrorCode = code => RETRYABLE_ERROR_CODES.has(code);

class ServerStatus {
  constructor({ maxLogs = 300, maxCompletedJobs = 20, secrets = [] } = {}) {
    this.startedAt = new Date().toISOString();
    this.logs = [];
    this.jobs = [];
    this.sequence = 0;
    this.maxLogs = maxLogs;
    this.maxCompletedJobs = maxCompletedJobs;
    this.secrets = new Set();
    for (const secret of [...secrets, process.env.SPOTIFY_CLIENT_ID, process.env.SPOTIFY_CLIENT_SECRET, process.env.SLSK_USER, process.env.SLSK_PW]) this.addSecret(secret);
  }

  addSecret(value) { if (typeof value === "string" && value) this.secrets.add(value); }

  clean(value) {
    let text = String(value).replace(/\u001b\[[0-?]*[ -/]*[@-~]/g, "");
    for (const secret of [...this.secrets].sort((a, b) => b.length - a.length)) text = text.split(secret).join("[redacted]");
    return text
      .replace(/\b(Bearer|Basic)\s+[A-Za-z0-9+/=._~-]+/gi, "$1 [redacted]")
      .replace(/((?:access_token|refresh_token|client_secret|password|authorization)["']?\s*[=:]\s*["']?)[^\s&"',}]+/gi, "$1[redacted]")
      .replace(/([?&](?:code|access_token|refresh_token|client_secret)=)[^&\s]+/gi, "$1[redacted]")
      .slice(0, 2000);
  }

  log(level, message, jobId = null) {
    for (const line of this.clean(message).split(/\r?\n/).filter(line => line.trim())) {
      this.logs.push({ id: ++this.sequence, timestamp: new Date().toISOString(), level, message: line, jobId });
    }
    if (this.logs.length > this.maxLogs) this.logs.splice(0, this.logs.length - this.maxLogs);
  }

  captureConsole() {
    const originals = {};
    for (const method of ["log", "warn", "error"]) {
      originals[method] = console[method];
      console[method] = (...args) => {
        const message = util.format(...args);
        this.log(method === "log" ? "info" : method, message);
        originals[method].call(console, this.clean(message));
      };
    }
    return () => { for (const method of Object.keys(originals)) console[method] = originals[method]; };
  }

  startJob({ playlistName, playlistId, fileTypePreference, existingAction = "copy", directory, total, tracks = [] }) {
    const job = {
      id: crypto.randomUUID(), playlistName: this.clean(playlistName || "Downloads"),
      directory: this.clean(directory), total, processed: 0, downloaded: 0, skipped: 0, copied: 0, failed: 0, needsReview: 0,
      state: total ? "running" : "completed", currentTrack: "", startedAt: new Date().toISOString(), completedAt: null,
      playlistId, fileTypePreference, existingAction, omitted: 0, elsewhere: 0, currentTrackId: null,
      activeTrackIds: [],
      tracks: tracks.map((track, index) => ({ id: String(index), uri: track.uri,
        artist: this.clean(track.displayArtist || track.artist), title: this.clean(track.displayTitle || track.title),
        state: "queued", percent: null, message: "" })),
    };
    if (!total) job.completedAt = job.startedAt;
    this.jobs.unshift(job);
    let completed = 0;
    this.jobs = this.jobs.filter(item => ["running", "cancelling"].includes(item.state) || ++completed <= this.maxCompletedJobs);
    this.log("info", `${job.playlistName}: started a batch of ${total} songs. Destination: ${job.directory}`, job.id);
    return job;
  }

  beginTrack(job, artist, title, row) {
    job.currentTrack = this.clean(`${artist} - ${title}`);
    job.currentTrackId = row ? row.id : null;
    if (row && !job.activeTrackIds.includes(row.id)) job.activeTrackIds.push(row.id);
    this.log("info", `${job.playlistName}: song ${row ? Number(row.id) + 1 : job.processed + 1}/${job.total} - ${job.currentTrack}`, job.id);
  }

  trackProgress(job, row, progress) {
    if (!row || !["queued", "searching", "downloading", "verifying"].includes(row.state) || !["searching", "downloading", "verifying"].includes(progress.state)) return;
    row.state = progress.state;
    row.percent = Number.isFinite(progress.percent) ? Math.max(0, Math.min(99, progress.percent)) : null;
    if (Number.isFinite(progress.receivedBytes)) row.receivedBytes = Math.max(0, progress.receivedBytes);
    if (Number.isFinite(progress.totalBytes)) row.totalBytes = Math.max(0, progress.totalBytes);
    if (progress.extended !== undefined) row.extended = !!progress.extended;
    if (progress.finishing !== undefined) row.finishing = !!progress.finishing;
    if (Number.isFinite(progress.elapsedMs)) row.elapsedMs = progress.elapsedMs;
    if (progress.message !== undefined) row.message = this.clean(progress.message);
    if (progress.searchStage) row.searchStage = this.clean(progress.searchStage);
    if (progress.searchQuery) row.searchQuery = this.clean(progress.searchQuery);
    if (progress.searchQueued !== undefined) row.searchQueued = !!progress.searchQueued;
    if (progress.searchWaitReason !== undefined) row.searchWaitReason = this.clean(progress.searchWaitReason);
    if (progress.searchWaitUntil !== undefined) row.searchWaitUntil = progress.searchWaitUntil;
    if (progress.searchQueuePosition !== undefined) row.searchQueuePosition = progress.searchQueuePosition;
    if (Number.isFinite(progress.searchQueryMs)) row.searchQueryMs = progress.searchQueryMs;
    if (Number.isFinite(progress.searchQueuedMs)) row.searchQueuedMs = progress.searchQueuedMs;
    if (Array.isArray(progress.searchDetails)) row.searchDetails = progress.searchDetails.slice(-20).map(item => ({ ...item, query: this.clean(item.query), stage: this.clean(item.stage) }));
    if (progress.match) row.match = { score: progress.match.score, file: this.clean(progress.match.file), reason: this.clean(progress.match.reason) };
    if (progress.attempt !== undefined) row.attempt = progress.attempt;
    if (progress.retryCount !== undefined) {
      if (progress.retryCount > (row.retryCount || 0)) this.log('warn', `${row.artist} - ${row.title}: ${this.clean(progress.retryReason || 'Source transfer failed.')} Retrying with a different peer (${progress.retryCount}/3).`, job.id);
      row.retryCount = progress.retryCount;
    }
  }

  finishTrack(job, result, error, trackRow) {
    const row = trackRow || (job.tracks && job.tracks.find(track => track.id === job.currentTrackId));
    if (row && row.done) return;
    if (row) row.done = true;
    job.processed++;
    const label = row ? `${row.artist} - ${row.title}` : job.currentTrack;
    if (error) {
      job.failed++;
      if (row) {
        row.errorCode = error.code || 'DOWNLOAD_ERROR';
        row.retryable = isRetryableErrorCode(error.code);
        row.state = error.code === 'WRONG_VERSION_PRESENT' ? 'wrong_version' : error.code === "NOT_FOUND" ? "not_found" : "failed";
        row.message = this.clean(error.message || error);
      }
      this.log("error", `${label}: ${error.message || error}`, job.id);
    } else {
      const status = result && result.status;
      if (status === 'needs review') job.needsReview++;
      else if (status === "already downloaded") job.skipped++;
      else if (status === "copied existing download") job.copied++;
      else if (status === "skipped by choice") job.omitted++;
      else if (status === "exists in another playlist") job.elsewhere++;
      else job.downloaded++;
      if (row) {
        row.errorCode = '';
        row.retryable = false;
        if (result && result.fileRevision) row.fileRevision = result.fileRevision;
        row.state = ({ 'needs review': 'needs_review', "already downloaded": "exists", "copied existing download": "copied", "skipped by choice": "skipped", "exists in another playlist": "exists_elsewhere" })[status] || "complete";
        if (result && result.match) row.match = { ...result.match, file: this.clean(result.match.file), reason: this.clean(result.match.reason) };
        if (status === 'needs review') row.reviewId = result.reviewId;
        row.percent = ["complete", "copied", "exists"].includes(row.state) ? 100 : null;
        row.message = status === "exists in another playlist" ? "Kept in its existing folder; no copy requested." : "";
        if (status === 'needs review') row.message = 'Review this possible match in Needs checking.';
        if (result && result.attempts > 1 && status === 'downloaded') row.message = `Completed after ${result.attempts - 1} different-peer ${result.attempts === 2 ? 'retry' : 'retries'}.`;
      }
      this.log("success", `${label}: ${status || "downloaded"}`, job.id);
    }
    if (row) job.activeTrackIds = job.activeTrackIds.filter(id => id !== row.id);
    const next = job.tracks.find(item => job.activeTrackIds.includes(item.id));
    job.currentTrackId = next ? next.id : null;
    job.currentTrack = next ? `${next.artist} - ${next.title}` : "";
  }

  completeJob(job) {
    job.state = "completed";
    job.completedAt = new Date().toISOString();
    job.currentTrack = "";
    job.currentTrackId = null;
    job.activeTrackIds = [];
    this.log(job.failed ? "warn" : "success", `${job.playlistName}: complete. ${job.downloaded} downloaded, ${job.skipped} already present, ${job.copied} copied, ${job.omitted} skipped by choice, ${job.elsewhere} kept elsewhere, ${job.failed} failed, ${job.needsReview} awaiting review.`, job.id);
  }

  requestCancel(job) {
    if (job.state !== "running") return;
    job.state = "cancelling";
    this.log("warn", `${job.playlistName}: cancellation requested${job.currentTrack ? ` - ${job.currentTrack}` : ""}.`, job.id);
  }

  cancelJob(job) {
    job.state = "cancelled";
    job.completedAt = new Date().toISOString();
    job.currentTrack = "";
    job.currentTrackId = null;
    job.activeTrackIds = [];
    for (const row of job.tracks || []) if (["queued", "searching", "downloading", "verifying", "skipping"].includes(row.state)) { row.state = "cancelled"; row.percent = null; }
    job.cancelled = Math.max(0, job.total - job.processed);
    this.log("warn", `${job.playlistName}: cancelled after ${job.processed}/${job.total} songs. ${job.cancelled} not processed. Completed files have been kept.`, job.id);
  }

  snapshot() {
    return {
      version: 1, startedAt: this.startedAt, serverTime: new Date().toISOString(),
      activeJobs: this.jobs.filter(job => ["running", "cancelling"].includes(job.state)).length,
      jobs: this.jobs.map(job => ({ ...job, tracks: job.tracks.map(row => ({ ...row })) })), logs: this.logs.map(entry => ({ ...entry })),
    };
  }
}

module.exports = { ServerStatus, isRetryableErrorCode };
