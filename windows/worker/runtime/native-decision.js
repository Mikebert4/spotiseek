const path = require('node:path');
const { randomUUID } = require('node:crypto');
const { cancelledError } = require('./cancellation');
const { sourceKey } = require('./track-match');

const formats = new Set(['.mp3', '.flac', '.m4a', '.aiff']);
const failureCodes = new Set(['NOT_FOUND', 'NO_ALTERNATIVE_PEER', 'PEERS_BUSY', 'SEARCH_INCOMPLETE', 'SEARCH_TIMEOUT', 'SEARCH_FAILED']);

function toWireSource(source) {
  if (!source) return null;
  return { user: source.user, file: source.file, size: Number(source.size), durationSeconds: source.duration,
    slotsAvailable: source.slots === true, speed: Number(source.speed) || 0,
    bitrate: source.bitrate == null ? null : String(source.bitrate) };
}

function fromWireCandidate(candidate) {
  const source = candidate?.source;
  if (!source || typeof source.user !== 'string' || !source.user.trim() || source.user.length > 256 ||
      typeof source.file !== 'string' || !source.file.trim() || source.file.length > 1500 ||
      /[\x00-\x1f]/.test(source.user + source.file) ||
      !Number.isSafeInteger(source.size) || source.size < 1 ||
      !Number.isInteger(candidate.score) || candidate.score < 60 || candidate.score > 100)
    throw new Error('The native search returned an invalid source.');
  const fileType = path.win32.extname(source.file).toLowerCase();
  if (!formats.has(fileType)) throw new Error('The native search returned an unsupported file type.');
  return {
    source: { user: source.user, file: source.file, size: source.size, fileType,
      duration: Number.isFinite(source.durationSeconds) ? source.durationSeconds : undefined,
      slots: source.slotsAvailable === true, speed: Number(source.speed) || 0, bitrate: source.bitrate },
    score: candidate.score,
    reason: typeof candidate.reason === 'string' ? candidate.reason.slice(0, 300) : '',
    query: typeof candidate.query === 'string' ? candidate.query.slice(0, 2048) : undefined
  };
}

function decodeDecision(answer, approvedSource) {
  if (answer?.kind === 'selected') {
    const match = fromWireCandidate(answer.match);
    const approved = approvedSource && sourceKey(approvedSource) === sourceKey(match.source);
    if (!match.source.slots || (match.score < 90 && !approved))
      throw new Error('The native search returned a source that is not approved for transfer.');
    return { selected: match.source, match };
  }
  if (answer?.kind === 'review' && Array.isArray(answer.candidates) &&
      answer.candidates.length > 0 && answer.candidates.length <= 3)
    return { candidates: answer.candidates.map(fromWireCandidate) };
  if (answer?.kind === 'failed' && failureCodes.has(answer.code))
    throw Object.assign(new Error(typeof answer.message === 'string' ?
      answer.message.slice(0, 400) : 'The native search did not find an available source.'), { code: answer.code });
  throw new Error('The native search returned an invalid decision.');
}

// One exchange per transfer attempt. Only the owning worker can resolve the
// local waiter, and each answer is consumed at most once.
class NativeDecisionExchange {
  constructor(send) {
    this.send = send;
    this.waiters = new Map();
  }

  request(transferId, { track, preference, context, busy, signal, onProgress, approvedSource, maxMs }) {
    const id = randomUUID().replaceAll('-', '');
    const { artist, title, album, artists, durationMs, feedback } = track;
    return new Promise((resolve, reject) => {
      if (signal.aborted) return reject(cancelledError());
      const remove = () => { this.waiters.delete(id); signal.removeEventListener('abort', abort); };
      const abort = () => {
        remove();
        reject(cancelledError());
        try { this.send({ type: 'decision-cancel', id: transferId, decisionId: id }); }
        catch { /* The parent may already have stopped. */ }
      };
      const complete = value => {
        remove();
        try { resolve(decodeDecision(value, approvedSource)); }
        catch (error) { reject(error); }
      };
      this.waiters.set(id, { complete, onProgress });
      signal.addEventListener('abort', abort, { once: true });
      try {
        this.send({ type: 'decision-request', id: transferId, decisionId: id, request: {
          track: { artist, title, album, artists, durationMilliseconds: durationMs || 0 },
          preference, feedback: feedback && { accepted: feedback.accepted, rejected: feedback.rejected },
          excludedPeers: [...context.excludedPeers], busySources: [...busy],
          lastError: context.lastError && { code: context.lastError.code, message: context.lastError.message },
          forceFresh: context.forceFresh === true, approvedSource: toWireSource(approvedSource), maximumSearchMs: maxMs
        } });
        context.forceFresh = false;
      } catch (error) {
        remove();
        reject(error);
      }
    });
  }

  receive(message) {
    const waiter = this.waiters.get(message.decisionId);
    if (!waiter) return;
    if (message.type === 'decision-answer') waiter.complete(message.answer);
    else if (message.type === 'decision-progress') waiter.onProgress(message.progress);
  }
}

module.exports = { NativeDecisionExchange, decodeDecision };
