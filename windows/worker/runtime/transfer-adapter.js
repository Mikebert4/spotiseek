const fs = require('node:fs');
const net = require('node:net');
const peerError = message => Object.assign(new Error(message), { code: 'PEER_ERROR' });

// Keep the installed client's connection negotiation, but stream each requested file
// to disk and give it its own cancellation handle. No dependency files are edited.
function createFileTransfer({ stack, messageFactory, connect = net.createConnection, createWriteStream = fs.createWriteStream } = {}) {
  return (host, port, token, user, noPierce) => {
    let record, output, received = 0, expected, ended = false, finishing = false, header = Buffer.alloc(0), offsetTimer, finalError;
    let closeResolve;
    const closed = new Promise(resolve => { closeResolve = resolve; });
    const conn = connect({ host, port });
    const finish = error => {
      if (error) finalError = error;
      if (ended) return;
      ended = true; clearTimeout(offsetTimer); conn.destroy();
      const done = () => {
        closeResolve();
        if (record && !record.cancelled && typeof record.cb === 'function') record.cb(finalError || null, { path: record.path });
      };
      if (output && !output.closed) {
        output.once('close', done);
        if (error) output.destroy(); else output.end();
      } else done();
    };
    const attach = transferToken => {
      const transfer = stack.downloadTokens[transferToken];
      const key = transfer && `${transfer.user}_${transfer.file}`;
      const found = key && stack.download[key];
      if (!found || found.cancelled || !found.path || found.socket) { finish(new Error('The transfer is no longer requested.')); return false; }
      record = found;
      expected = Number(record.expectedSize || transfer.size);
      if (!Number.isSafeInteger(expected) || expected <= 0) { finish(peerError('Invalid transfer size.')); return false; }
      record.socket = conn; record.closed = closed;
      record.stop = () => { record.cancelled = true; finish(new Error('Transfer cancelled.')); return closed; };
      output = createWriteStream(record.path, { flags: 'wx' });
      output.on('error', error => finish(error));
      output.on('drain', () => { if (!ended && !finishing) conn.resume(); });
      return true;
    };
    conn.on('connect', () => {
      if (noPierce) {
        if (!attach(token)) return;
        conn.write(messageFactory.to.peer.peerInit(stack.currentLogin, 'F', token).getBuff());
        offsetTimer = setTimeout(() => { if (!ended) conn.write(Buffer.alloc(8)); }, 1000);
      } else conn.write(messageFactory.to.peer.pierceFw(token).getBuff());
    });
    conn.on('data', data => {
      if (ended || finishing) return;
      if (!noPierce && !record) {
        header = Buffer.concat([header, data]);
        if (header.length < 4) return;
        const transferToken = header.subarray(0, 4).toString('hex');
        data = header.subarray(4); header = Buffer.alloc(0);
        if (!attach(transferToken)) return;
        conn.write(Buffer.alloc(8));
      }
      if (!data.length) return;
      if (received + data.length > expected) { finish(peerError('The source sent more data than its advertised file size.')); return; }
      received += data.length;
      if (!output.write(data)) conn.pause();
      if (record.stream) record.stream.push(data);
      if (received === expected) {
        finishing = true; conn.pause();
        if (record.stream) record.stream.push(null);
        finish();
      }
    });
    conn.on('error', error => finish(peerError(`The source connection failed (${error.code || 'network error'}).`)));
    conn.on('close', () => { if (!ended) finish(peerError('The source disconnected before the file was complete.')); });
    conn.setTimeout(90000, () => finish(peerError('The source connection timed out.')));
    return conn;
  };
}

async function releaseTransfer(stack, file, record) {
  const key = `${file.user}_${file.file}`;
  if (!record || stack.download[key] !== record) return;
  record.cancelled = true;
  if (record.stop) await record.stop();
  if (stack.download[key] === record) delete stack.download[key];
  for (const [token, transfer] of Object.entries(stack.downloadTokens)) {
    if (transfer.user === file.user && transfer.file === file.file) delete stack.downloadTokens[token];
  }
}

function installTransfers() {
  const filename = require.resolve('slsk-client/lib/peer/download-peer-file');
  require(filename);
  require.cache[filename].exports = createFileTransfer({ stack: require('slsk-client/lib/stack'), messageFactory: require('slsk-client/lib/message-factory') });
}
module.exports = { createFileTransfer, releaseTransfer, installTransfers };
