const path = require('node:path');
const os = require('node:os');
const fs = require('node:fs');
const crypto = require('node:crypto');
const { likedSongsDirectory, safePathPart } = require('./download-paths');
const { existingSongFile, isNonEmptyFile } = require('./download-history');
const { cancelledError, throwIfCancelled } = require('./cancellation');
const { TransferBudget } = require('./transfer-budget');
const { releaseTransfer } = require('./transfer-adapter');
const { digest } = require('./match-memory');

const peerKey = value => typeof value === 'string' ? value.trim().toLowerCase() : '';
const retryable = error => ['PEER_ERROR', 'PEER_UNAVAILABLE', 'NO_PROGRESS', 'STALLED', 'REJECTED_CONTENT'].includes(error.code);
const localFileErrors = new Set(['EACCES', 'EPERM', 'ENOENT', 'ENOSPC', 'EIO', 'EROFS', 'EEXIST', 'EMFILE', 'ENFILE', 'ENAMETOOLONG', 'EINVAL', 'EBUSY', 'EISDIR', 'ENOTDIR', 'EDQUOT']);

async function downloadSong(args) {
  const context = { excludedPeers: new Set(), results: null, budget: null, lastError: null };
  const onProgress = args.onProgress || (() => {});
  for (let attempt = 1; attempt <= 4; attempt++) {
    throwIfCancelled(args.options && args.options.signal);
    const limit = context.budget && context.budget.snapshot().error;
    if (limit && ['MAX_DURATION', 'FINAL_WINDOW'].includes(limit.code)) throw limit;
    const prefix = attempt > 1 ? `Retry ${attempt - 1} of 3 with a different peer. ` : '';
    try {
      const result = await downloadAttempt({ ...args, context,
        onProgress: progress => onProgress({ ...progress, attempt, maxAttempts: 4, retryCount: attempt - 1,
          message: prefix + (progress.message || ''), retryReason: attempt > 1 ? context.lastError.message : undefined }) });
      return { ...result, attempts: attempt };
    } catch (error) {
      if (!retryable(error) || !peerKey(error.peer)) throw error;
      context.excludedPeers.add(peerKey(error.peer)); context.lastError = error;
      if (error.code === 'PEER_UNAVAILABLE') { context.results = null; context.forceFresh = true; }
      if (attempt === 4) {
        error.message = `All four different-peer attempts failed (three retries). Last error: ${error.message}`;
        throw error;
      }
    }
  }
}

async function downloadAttempt({ client, selectResult, searcher, busy, artist, title, preference, directory = likedSongsDirectory,
  onTemporaryFile = () => {}, onProgress = () => {}, existingAction = 'copy', options = {}, context }) {
  throwIfCancelled(options.signal);
  const existing = existingSongFile(directory, artist, title, preference);
  if (existing) return { path: existing, status: 'already downloaded' };
  if (!client) throw new Error('Soulseek is not connected yet. Try again in a moment.');
  if (context.budget) context.budget.pauseForSearch();
  const stack = require('slsk-client/lib/stack');
  onProgress({ state: 'searching', percent: null, receivedBytes: 0, totalBytes: 0, extended: false, finishing: !!(context.budget && context.budget.graceDeadline !== null) });
  return new Promise((resolve, reject) => {
    let settled = false, temporary, selected, record, budget, budgetTimer, sourceKey, match, receivedBytes = 0, expectedSize, lastReport = 0;
    const searchAbort = new AbortController();
    const removeTemporary = () => { if (temporary) { try { fs.unlinkSync(temporary); } catch (_) {} } };
    const abort = () => finish(cancelledError());
    const normalSearchLimit = searcher ? searcher.pacedQueues ? Infinity : searcher.maxMs + searcher.maxQueueMs + 2000 : 10000;
    const graceRemaining = context.budget && context.budget.graceDeadline !== null ? Math.max(1, context.budget.graceDeadline - context.budget.now()) : Infinity;
    const searchLimit = Math.min(normalSearchLimit, graceRemaining);
    const searchTimer = Number.isFinite(searchLimit) ? setTimeout(() => finish(Object.assign(new Error('The search did not return before its deadline.'), { code: 'SEARCH_TIMEOUT' })), searcher ? searchLimit : 10000) : null;
    const finish = async (error, result) => {
      if (settled) return;
      settled = true; clearTimeout(searchTimer); clearInterval(budgetTimer);
      searchAbort.abort();
      if (options.signal) options.signal.removeEventListener('abort', abort);
      if (error && selected) error.peer = selected.user;
      try { if (sourceKey) await releaseTransfer(stack, selected, record); }
      finally {
        if (sourceKey) busy.delete(sourceKey);
        removeTemporary();
        if (error) reject(error); else resolve(result);
      }
    };
    if (options.signal) { options.signal.addEventListener('abort', abort, { once: true }); if (options.signal.aborted) { abort(); return; } }
    const report = () => {
      if (settled || !budget) return;
      const timing = budget.snapshot();
      if (timing.error) { finish(timing.error); return; }
      onProgress({ state: 'downloading', percent: Math.min(99, Math.floor(100 * receivedBytes / expectedSize)),
        receivedBytes, totalBytes: expectedSize, extended: timing.extended, finishing: timing.finishing, elapsedMs: Math.floor(timing.ageMs),
        match: match && { score: match.score, file: selected.file, reason: match.reason },
        message: timing.finishing ? 'Final 30-second finishing window.' : timing.extended ? 'Still receiving data; extended download.' : '' });
    };
    const searched = async (error, results, found) => {
      if (settled) return;
      clearTimeout(searchTimer);
      try {
        if (error) throw error;
        if (found && found.candidates) { await finish(null, { status: 'needs review', candidates: found.candidates }); return; }
        const collected = new Map((context.results || []).map(result => [`${result.user}_${result.file}`, result]));
        for (const result of Array.isArray(results) ? results : []) collected.set(`${result.user}_${result.file}`, result);
        context.results = [...collected.values()];
        selected = found ? found.selected : selectResult(context.results.filter(result => !context.excludedPeers.has(peerKey(result.user)) && !busy.has(`${result.user}_${result.file}`)), preference, title);
        match = found && found.match;
        if (!selected) {
          if (context.excludedPeers.size) throw Object.assign(new Error(`No different peer is currently available after ${context.excludedPeers.size} failed peer${context.excludedPeers.size === 1 ? '' : 's'}. Last error: ${context.lastError.message}`), { code: 'NO_ALTERNATIVE_PEER' });
          throw Object.assign(new Error('No matching source found with an available transfer.'), { code: 'NOT_FOUND' });
        }
        if (options.findMatch && (context.excludedPeers.has(peerKey(selected.user)) || busy.has(selected.user + '_' + selected.file)))
          throw Object.assign(new Error('The selected peer is no longer available for this transfer.'), { code: 'PEER_UNAVAILABLE' });
        expectedSize = Number(selected.size);
        if (!Number.isSafeInteger(expectedSize) || expectedSize <= 0) throw Object.assign(new Error('The source did not report a valid file size.'), { code: 'PEER_ERROR' });
        const name = `${safePathPart(`${artist} - ${title}`)}${selected.fileType}`;
        const destination = path.join(directory, name);
        const candidates = [...new Set([destination, path.join(os.homedir(), 'tmp', 'slsk', name), path.join(likedSongsDirectory, name)])];
        for (const candidate of candidates) {
          if (existingAction === 'download' && candidate !== destination) continue;
          if (!fs.existsSync(candidate)) continue;
          const stat = fs.statSync(candidate);
          if (candidate === destination && stat.isFile() && stat.size > 0) { await finish(null, { path: destination, status: 'already downloaded' }); return; }
          if (stat.isFile() && stat.size === expectedSize) {
            if (candidate !== destination) fs.copyFileSync(candidate, destination, fs.constants.COPYFILE_EXCL);
            await finish(null, { path: destination, status: candidate === destination ? 'already downloaded' : 'copied existing download' }); return;
          }
          if (candidate === destination) throw new Error('The destination is empty or is not a song file. It has been kept unchanged.');
        }
        sourceKey = `${selected.user}_${selected.file}`;
        busy.add(sourceKey);
        temporary = path.join(directory, `.${name}.${crypto.randomUUID()}.partial`);
        await onTemporaryFile(temporary);
        if (settled) return;
        throwIfCancelled(options.signal);
        if (!context.budget) context.budget = new TransferBudget(options.timing);
        budget = context.budget; budget.resume(); budget.beginAttempt();
        if (options.onBudget) options.onBudget(budget, report);
        budgetTimer = setInterval(report, options.tickMs || 500);
        report();
        if (settled) return;
        const stream = { push: chunk => {
          if (!chunk || settled) return;
          receivedBytes += chunk.length; budget.progress(receivedBytes);
          if (Date.now() - lastReport >= 250) { lastReport = Date.now(); report(); }
        } };
        client.download({ file: selected, path: temporary }, async error => {
          if (settled) return;
          try {
            if (error) throw Object.assign(new Error(`Error downloading from Soulseek: ${error.message || 'source transfer failed'}`), { code: localFileErrors.has(error.code) || error.code === 'CANCELLED' ? error.code : error.message === 'User not exist' ? 'PEER_UNAVAILABLE' : 'PEER_ERROR' });
            onProgress({ state: 'verifying', percent: 99, receivedBytes, totalBytes: expectedSize });
            const stat = fs.statSync(temporary);
            if (!stat.isFile() || stat.size !== expectedSize) throw Object.assign(new Error('Incomplete download; the received file size does not match the source.'), { code: 'PEER_ERROR' });
            if (options.track && options.track.feedback && options.track.feedback.hashes && options.track.feedback.hashes.length) {
              const hash = await digest(temporary);
              if (settled) return;
              throwIfCancelled(options.signal);
              if (options.track.feedback.hashes.includes(hash)) throw Object.assign(new Error('This audio file was previously marked as the wrong version.'), { code: 'REJECTED_CONTENT' });
            }
            if (fs.existsSync(destination)) {
              if (!isNonEmptyFile(destination)) throw new Error('The destination is empty or is not a song file. It has been kept unchanged.');
              finish(null, { path: destination, status: 'already downloaded' });
            } else { fs.copyFileSync(temporary, destination, fs.constants.COPYFILE_EXCL); finish(null, { path: destination, status: 'downloaded', source: selected,
              match: match && { score: match.score, file: selected.file, reason: match.reason } }); }
          } catch (failure) { finish(failure); }
        }, stream);
        record = stack.download[sourceKey];
        if (record) record.expectedSize = expectedSize;
      } catch (failure) { if (sourceKey && !record) record = stack.download[sourceKey]; finish(failure); }
    };
    try {
      if (searcher) {
        const track = { artist, title, ...options.track };
          searcher.find({ track, preference, context, busy, signal: searchAbort.signal, onProgress, approvedSource: track.approvedSource, maxMs: Number.isFinite(searchLimit) ? Math.max(1, searchLimit - 250) : undefined })
          .then(found => searched(null, context.results, found), error => searched(error));
        return;
      }
      const cached = context.results && selectResult(context.results.filter(result => !context.excludedPeers.has(peerKey(result.user)) && !busy.has(`${result.user}_${result.file}`)), preference, title);
      if (cached) queueMicrotask(() => searched(null, context.results));
      else client.search({ req: `${artist} ${title}`, timeout: 3000 }, searched);
    }
    catch (failure) { finish(failure); }
  });
}
module.exports = { downloadSong };
