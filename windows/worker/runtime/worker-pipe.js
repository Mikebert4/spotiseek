const { timingSafeEqual } = require('node:crypto');
const net = require('node:net');

const pipeKeyHeader = 'x-spotifyseek-worker-key';
const routes = {
  GET: /^\/(?:status|settings|skips|query-tickets\/[a-f0-9]{32})$/,
  PUT: /^\/(?:settings|skips|query-tickets\/[a-f0-9]{32}|native-decisions\/[a-f0-9]{32})$/,
  DELETE: /^\/query-tickets\/[a-f0-9]{32}$/,
  POST: /^\/(?:playlist\/preview|download|jobs\/[^/]+\/cancel|matches\/[^/]+\/(?:approve|reject)|tracks\/wrong-version|native-decisions\/poll)$/
};

function readWorkerPipeSession(env) {
  const name = env.SPOTIFYSEEK_PIPE_NAME;
  const key = env.SPOTIFYSEEK_PIPE_KEY;
  if (typeof name !== 'string' || !/^SpotifySeek-[a-f0-9]{32}$/.test(name) ||
      typeof key !== 'string' || !/^[A-F0-9]{64}$/.test(key)) {
    throw new Error('The native app did not provide a valid private worker connection.');
  }
  const address = '\\\\.\\pipe\\' + name;
  return {
    connect(httpServer) {
      let closing = false;
      const sockets = new Set();
      const retries = new Set();

      function openLane() {
        if (closing) return;
        const socket = net.createConnection(address);
        sockets.add(socket);
        socket.on('error', () => {}); // A parent pipe slot may not exist yet.
        socket.once('connect', () => {
          // Authenticate the child before the parent sends any HTTP requests.
          socket.write(key + '\n', error => {
            if (!error && !closing) httpServer.emit('connection', socket);
          });
        });
        socket.once('close', () => {
          sockets.delete(socket);
          if (closing) return;
          const retry = setTimeout(() => {
            retries.delete(retry);
            openLane();
          }, 200);
          retries.add(retry);
        });
      }

      for (let lane = 0; lane < 4; lane++) openLane();
      return () => {
        closing = true;
        for (const retry of retries) clearTimeout(retry);
        for (const socket of sockets) socket.destroy();
      };
    },
    authorize(req, res, next) {
      const supplied = req.get(pipeKeyHeader);
      if (req.get('origin') || typeof supplied !== 'string' || !/^[A-F0-9]{64}$/.test(supplied) ||
          !timingSafeEqual(Buffer.from(supplied, 'hex'), Buffer.from(key, 'hex'))) {
        res.set('Connection', 'close');
        return res.status(403).json({ error: 'Private worker connection required.' });
      }
      if (!Object.hasOwn(routes, req.method) || !routes[req.method].test(req.path))
        return res.status(404).json({ error: 'This route is unavailable in the native app.' });
      return next();
    }
  };
}

module.exports = { readWorkerPipeSession };
