const { EventEmitter } = require('node:events');
const events = new EventEmitter();
let installed = false;

function restriction(message, now = Date.now()) {
  message.int32(); const code = message.int32();
  if (code === 1 && message.int8() === 0 && /^BANNED$/i.test(message.str())) {
    return { until: now + 30 * 60000, reason: 'Soulseek has temporarily restricted this connection.' };
  }
  if (code !== 22) return null;
  const id = message.int32(), timestamp = message.int32(), user = message.str(), text = message.str();
  if (user.toLowerCase() !== 'server') return null;
  const ban = /\byou have been banned for\s+(\d+)\s+minutes?\b/i.exec(text);
  if (!ban) return null;
  const minutes = Math.min(1440, Math.max(1, Number(ban[1])));
  const until = (timestamp > 0 ? Math.min(now, timestamp * 1000) : now) + minutes * 60000;
  return { id, until, reason: 'Soulseek has temporarily restricted this connection.' };
}

function installServerSignals() {
  if (installed) return events;
  installed = true;
  const filename = require.resolve('slsk-client/lib/server');
  const Server = require(filename);
  require.cache[filename].exports = class ObservedServer extends Server {
    constructor(...args) {
      super(...args);
      const Messages = require('slsk-client/lib/messages');
      const messages = new Messages();
      let lastRestriction = 0;
      messages.on('message', message => {
        try {
          const signal = restriction(message);
          if (!signal) return;
          if (signal.id !== undefined) {
            const ack = Buffer.alloc(12); ack.writeUInt32LE(8); ack.writeUInt32LE(23, 4); ack.writeUInt32LE(signal.id, 8);
            if (!this.conn.destroyed) this.conn.write(ack);
          }
          if (signal.until > Date.now() && signal.until > lastRestriction) {
            lastRestriction = signal.until; events.emit('restriction', signal);
          }
        } catch (_) { /* Unrelated or malformed server messages cannot alter the pacing policy. */ }
      });
      this.conn.on('data', chunk => messages.write(chunk));
      this.conn.once('close', () => { messages.destroy(); events.emit('disconnected'); });
    }
  };
  return events;
}
module.exports = { installServerSignals, restriction };
