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
  async run(action) {
    const workers = new Set();
    const consume = async () => {
      while (!(this.signal && this.signal.aborted) && this.next < this.items.length) {
        const index = this.next++;
        this.active.set(index, { extended: false });
        try { await action(this.items[index], index); }
        finally { this.active.delete(index); this.checkTail(); }
      }
    };
    const start = () => {
      const requested = Number(this.getLimit());
      const limit = Math.max(1, Math.min(this.limit, Number.isFinite(requested) ? Math.floor(requested) : this.limit));
      this.onLimitChange(limit);
      while (!(this.signal && this.signal.aborted) && this.next < this.items.length && workers.size < limit) {
        const worker = consume();
        workers.add(worker);
        worker.then(() => workers.delete(worker), () => workers.delete(worker));
      }
    };
    start();
    while (workers.size) {
      await Promise.race([...workers]);
      start();
    }
  }
}
module.exports = { BatchRunner };
