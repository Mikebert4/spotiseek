const pageSize = 256;

// Collects the application's choices without changing any row until the last
// page is committed. A cursor is consumed once, even if the reply is lost.
class NativeRetrySelection {
  constructor(rows, signal) {
    this.failures = rows.map(row => ({ row, index: Number(row.id), code: String(row.errorCode).slice(0, 128) }));
    this.signal = signal;
    this.next = 0;
    this.chosen = [];
    const { promise, resolve } = Promise.withResolvers();
    this.complete = resolve;
    const abort = () => resolve([]);
    signal.addEventListener('abort', abort, { once: true });
    if (signal.aborted) abort();
    this.result = promise.finally(() => signal.removeEventListener('abort', abort));
  }

  page() {
    return this.failures.slice(this.next, this.next + pageSize);
  }

  snapshot() {
    return { from: this.next, failures: this.page().map(({ index, code }) => ({ index, code })) };
  }

  apply({ from, indices }) {
    if (this.signal.aborted || from !== this.next || this.next >= this.failures.length) return false;
    const page = this.page();
    const eligible = new Map(page.map(({ index, row }) => [index, row]));
    if (indices.some((index, position) => !eligible.has(index) || (position > 0 && index <= indices[position - 1])))
      return false;
    this.chosen.push(...indices.map(index => eligible.get(index)));
    this.next += page.length;
    if (this.next === this.failures.length) this.complete(this.chosen);
    return true;
  }
}

module.exports = { NativeRetrySelection, pageSize };
