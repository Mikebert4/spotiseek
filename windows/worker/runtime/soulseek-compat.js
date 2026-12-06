const { Writable } = require("node:stream");
const { performance } = require("node:perf_hooks");

class RecentRequests {
  constructor({ maxEntries = 10000, ttlMs = 300000, now = Date.now, maxKeyLength = 4096 } = {}) {
    this.entries = new Map();
    this.maxEntries = maxEntries;
    this.ttlMs = ttlMs;
    this.now = now;
    this.maxKeyLength = maxKeyLength;
  }
  prune() {
    const now = this.now();
    for (const [key, expires] of this.entries) {
      if (expires > now) break;
      this.entries.delete(key);
    }
  }
  // slsk-client only uses indexOf/push; preserve that interface without a linear scan.
  indexOf(key) {
    if (typeof key !== "string" || key.length > this.maxKeyLength) return 0;
    this.prune();
    return this.entries.has(key) ? 0 : -1;
  }
  push(key) {
    if (typeof key !== "string" || key.length > this.maxKeyLength) return this.length;
    this.prune();
    this.entries.delete(key);
    this.entries.set(key, this.now() + this.ttlMs);
    while (this.entries.size > this.maxEntries) this.entries.delete(this.entries.keys().next().value);
    return this.length;
  }
  get length() { return this.entries.size; }
}

function createMessagesClass(Message, stats, { maxFrameBytes = 16 * 1024 * 1024, maxQueuedBytes = 32 * 1024 * 1024, framesPerTurn = 128 } = {}) {
  return class FairMessages extends Writable {
    constructor() { super(); this.rest = Buffer.alloc(0); this.discarding = false; }
    write(chunk, encoding, callback) {
      if (this.discarding) {
        const done = typeof encoding === "function" ? encoding : callback;
        if (done) done();
        return true;
      }
      if (this.writableLength + chunk.length + this.rest.length > maxQueuedBytes) {
        this.discarding = true;
        this.rest = Buffer.alloc(0);
        stats.droppedBuffers++;
        const done = typeof encoding === "function" ? encoding : callback;
        if (done) done();
        return true;
      }
      return super.write(chunk, encoding, callback);
    }
    _write(chunk, encoding, done) {
      if (this.discarding) { done(); return; }
      const data = this.rest.length ? Buffer.concat([this.rest, chunk]) : chunk;
      this.rest = Buffer.alloc(0);
      let offset = 0;
      const drain = () => {
        if (this.discarding) { done(); return; }
        const started = performance.now();
        let count = 0;
        while (data.length - offset >= 4) {
          const size = data.readUInt32LE(offset);
          if (size > maxFrameBytes) {
            this.discarding = true;
            stats.invalidMessages++;
            done();
            return;
          }
          if (size + 4 > data.length - offset) break;
          try { this.emit("message", new Message(data.subarray(offset, offset + size + 4))); }
          catch (_) { this.discarding = true; stats.invalidMessages++; done(); return; }
          stats.messages++;
          offset += size + 4;
          if (++count >= framesPerTurn || performance.now() - started >= 8) {
            if (offset < data.length) { setImmediate(drain); return; }
            break;
          }
        }
        this.rest = Buffer.from(data.subarray(offset));
        done();
      };
      drain();
    }
    reset() { this.rest = Buffer.alloc(0); this.discarding = false; }
  };
}

function installCompatibility() {
  require('./search-metadata').installSearchMetadata();
  require("./transfer-adapter").installTransfers();
  const stats = { messages: 0, invalidMessages: 0, droppedBuffers: 0 };
  const stack = require("slsk-client/lib/stack");
  const cache = new RecentRequests();
  stack.peerSearchRequests = cache;
  const messagePath = require.resolve("slsk-client/lib/messages");
  require(messagePath);
  require.cache[messagePath].exports = createMessagesClass(require("slsk-client/lib/message"), stats);
  return () => ({ ...stats, cachedRequests: cache.length, cacheLimit: cache.maxEntries });
}

module.exports = { RecentRequests, createMessagesClass, installCompatibility };
