const readline = require('node:readline');

function attachShutdownControl(input, server, { exit = code => process.exit(code), log = message => console.error(message) } = {}) {
  if (!input || !server || typeof server.shutdown !== 'function') throw new TypeError('A parent input stream and server shutdown function are required.');
  let shutdownPromise = null;
  const control = readline.createInterface({ input, crlfDelay: Infinity, terminal: false });
  control.on('line', line => {
    if (line.trim().toLowerCase() !== 'shutdown' || shutdownPromise) return;
    control.close();
    shutdownPromise = Promise.resolve()
      .then(() => server.shutdown())
      .then(() => exit(0), error => {
        log(`SpotifySeek worker shutdown failed: ${error && error.message ? error.message : 'unknown error'}`);
        exit(1);
      });
  });
  return { close: () => control.close(), get shutdownPromise() { return shutdownPromise; } };
}

module.exports = { attachShutdownControl };
