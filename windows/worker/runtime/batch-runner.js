class BatchRunner {
  constructor(items, limit, { signal, onTail = () => {}, getLimit = () => limit, onLimitChange = () => {} } = {}) {
    this.items = items; this.limit = limit; this.getLimit = getLimit; this.onLimitChange = onLimitChange; this.signal = signal; this.onTail = onTail;
    this.next = 0; this.active = new Map(); this.finishing = false;
  }
  update(index, progress) {
    const item = this.active.get(index);
    if (item) item.extended = progress.state === 'downloading' && progress.extended === true;
    this.checkTail();
  }
  checkTail() {
    if (this.finishing || (this.signal && this.signal.aborted) || this.next < this.items.length || !this.active.size) return;
    if ([...this.active.values()].every(item => item.extended)) { this.finishing = true; this.onTail(); }
  }
  snapshot() {
    return { next: this.next, total: this.items.length, active: this.active.size, maximum: this.limit };
  }

  async run(action, { waitForNativePlan = false } = {}) {
    const workers = new Set();
    let changed = Promise.withResolvers();
    let failure;
    const wake = () => changed.resolve();
    const consume = async index => {
      this.active.set(index, { extended: false });
      try { await action(this.items[index], index); }
      finally { this.active.delete(index); this.checkTail(); }
    };
    const capacity = limit => Math.min(this.items.length - this.next, Math.max(0, limit - workers.size));
    const launch = (limit, count) => {
      this.onLimitChange(limit);
      for (let remaining = count; remaining > 0 && !this.signal?.aborted; remaining--) {
        const worker = consume(this.next++);
        workers.add(worker);
        const done = () => { workers.delete(worker); wake(); };
        worker.then(done, error => { failure ??= { error }; done(); });
      }
    };
    if (waitForNativePlan) this.applyPlan = ({ from, count, limit }) => {
      if (this.signal?.aborted || failure || from !== this.next || !Number.isInteger(count) ||
          !Number.isInteger(limit) || limit < 1 || limit > this.limit || count < 1 || count > capacity(limit)) return false;
      launch(limit, count);
      return true;
    };
    this.signal?.addEventListener('abort', wake, { once: true });
    try {
      while (!failure && !this.signal?.aborted && (this.next < this.items.length || workers.size)) {
        if (!waitForNativePlan && this.next < this.items.length) {
          const requested = Number(this.getLimit());
          const limit = Math.max(1, Math.min(this.limit, Number.isFinite(requested) ? Math.floor(requested) : this.limit));
          launch(limit, capacity(limit));
        }
        await changed.promise;
        changed = Promise.withResolvers();
      }
    } finally {
      this.applyPlan = null;
      this.signal?.removeEventListener('abort', wake);
      await Promise.allSettled(workers);
    }
    if (failure) throw failure.error;
  }
}
module.exports = { BatchRunner };
