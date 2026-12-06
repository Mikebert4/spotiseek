const { cancelledError } = require('./cancellation');

const ticketId = /^[a-f0-9]{32}$/;
const maxTickets = 20;
const maxRetiredTickets = 128;
const idleMs = 30000;

class QueryTickets {
  constructor(search, clock = Date.now) {
    this.search = search;
    this.clock = clock;
    this.tickets = new Map();
    this.retired = new Map();
    this.sweeper = setInterval(() => this.expire(), 5000).unref();
  }

  expire() {
    const now = this.clock();
    for (const [id, ticket] of this.tickets)
      if (now - ticket.touched >= idleMs) this.remove(id);
    for (const [id, retiredAt] of this.retired)
      if (now - retiredAt >= idleMs) this.retired.delete(id);
  }

  start(id, body, owner) {
    this.expire();
    const { query, timeoutMs, queueTimeoutMs, fresh } = body || {};
    if (!ticketId.test(id) || typeof query !== 'string' || !query.trim() ||
        query.length > 2048 || /[\x00-\x1f]/.test(query) ||
        !Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000 ||
        (queueTimeoutMs != null && (!Number.isInteger(queueTimeoutMs) || queueTimeoutMs < 1 || queueTimeoutMs > 86400000)) ||
        typeof fresh !== 'boolean')
      return { status: 400, value: { error: 'Invalid native search query.' } };
    const existing = this.tickets.get(id);
    if (existing) return { status: 409, value: { error: 'The native query ticket already exists.' } };
    if (this.retired.has(id)) return { status: 409, value: { code: 'CANCELLED', error: 'This query ticket has been retired.' } };
    if (this.tickets.size >= maxTickets)
      return { status: 429, value: { code: 'SEARCH_QUEUE_TIMEOUT', error: 'The native query queue is full.' } };

    const controller = new AbortController();
    const now = this.clock();
    if (owner?.aborted) return { status: 404, value: { error: 'The matching request has ended.' } };
    const abort = () => this.remove(id);
    const ticket = { controller, owner, abort, touched: now, state: { phase: 'waiting' } };
    this.tickets.set(id, ticket);
    owner?.addEventListener('abort', abort, { once: true });
    const active = () => !controller.signal.aborted;
    const consumer = {
      signal: controller.signal,
      queueDeadline: queueTimeoutMs == null ? undefined : now + queueTimeoutMs,
      onQueued: queue => { if (active()) ticket.state = { phase: 'queued', queue }; },
      onStarted: () => { if (active()) ticket.state = { phase: 'searching' }; }
    };
    ticket.finished = Promise.resolve().then(() => {
      if (!active()) throw cancelledError();
      return this.search(query, timeoutMs, fresh, consumer);
    }).then(result => {
      if (active()) ticket.state = {
        phase: 'complete', cacheHit: result.cacheHit === true,
        queuedMs: result.queuedMs, queryMs: result.queryMs,
        sources: result.results.slice(0, 5000).map(toSource).filter(Boolean)
      };
    }).catch(error => {
      if (active()) ticket.state = { phase: 'failed', code: error.code || 'SEARCH_FAILED', error: 'The worker could not complete this search.' };
    });
    return { status: 202, value: ticket.state };
  }

  read(id) {
    this.expire();
    const ticket = this.tickets.get(id);
    if (!ticket) return null;
    ticket.touched = this.clock();
    return ticket.state;
  }

  remove(id) {
    if (!ticketId.test(id)) return;
    const ticket = this.tickets.get(id);
    this.tickets.delete(id);
    ticket?.owner?.removeEventListener('abort', ticket.abort);
    // A delayed PUT must not resurrect a ticket after a separate pipe lane cancels it.
    this.retired.delete(id);
    this.retired.set(id, this.clock());
    while (this.retired.size > maxRetiredTickets) this.retired.delete(this.retired.keys().next().value);
    ticket?.controller.abort();
  }

  close() {
    clearInterval(this.sweeper);
    for (const id of this.tickets.keys()) this.remove(id);
    this.retired.clear();
  }
}

function toSource(source) {
  const size = Number(source?.size);
  if (!source || typeof source.user !== 'string' || !source.user.trim() || source.user.length > 256 ||
      typeof source.file !== 'string' || !source.file.trim() || source.file.length > 1500 ||
      !Number.isSafeInteger(size) || size <= 0) return null;
  return {
    user: source.user, file: source.file, size,
    durationSeconds: Number(source.duration) > 0 && Number.isFinite(Number(source.duration)) ? Number(source.duration) : undefined,
    slotsAvailable: source.slots === true, speed: Math.max(0, Math.min(100000000, Number(source.speed) || 0)),
    bitrate: Number(source.bitrate) > 0 && Number.isFinite(Number(source.bitrate)) ? String(Number(source.bitrate)) : undefined,
    fileType: typeof source.fileType === 'string' && source.fileType.length <= 16 ? source.fileType : undefined
  };
}

module.exports = { QueryTickets };
