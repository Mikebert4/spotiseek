const test = require('node:test');
const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { readWorkerPipeSession } = require('../worker-pipe');

test('supervised launches reject missing or malformed pipe settings', () => {
  assert.throws(() => readWorkerPipeSession({}), /valid private worker connection/);
  assert.throws(() => readWorkerPipeSession({
    SPOTIFYSEEK_PIPE_NAME: 'arbitrary',
    SPOTIFYSEEK_PIPE_KEY: randomBytes(32).toString('hex').toUpperCase()
  }), /valid private worker connection/);
});

test('only authorised native routes are passed to the worker body parser', () => {
  const key = randomBytes(32).toString('hex').toUpperCase();
  const session = readWorkerPipeSession({
    SPOTIFYSEEK_PIPE_NAME: 'SpotifySeek-' + randomBytes(16).toString('hex'),
    SPOTIFYSEEK_PIPE_KEY: key
  });
  const authorize = ({ supplied, origin, method = 'GET', path = '/status' }) => {
    const headers = { 'x-spotifyseek-worker-key': supplied, origin };
    const result = { forwarded: false, closed: false, status: 200 };
    const response = {
      set(name, value) { if (name === 'Connection' && value === 'close') result.closed = true; },
      status(code) { result.status = code; return this; },
      json() {}
    };
    session.authorize({ method, path, get: header => headers[header] }, response, () => { result.forwarded = true; });
    return result;
  };

  assert.deepEqual(authorize({}), { forwarded: false, closed: true, status: 403 });
  assert.deepEqual(authorize({ supplied: key + ', ' + key }), authorize({}));
  assert.deepEqual(authorize({ supplied: randomBytes(32).toString('hex').toUpperCase() }), authorize({}));
  assert.deepEqual(authorize({ supplied: key, origin: 'http://127.0.0.1:3000' }), authorize({}));
  assert.deepEqual(authorize({ supplied: key, path: '/login' }), { forwarded: false, closed: false, status: 404 });
  assert.equal(authorize({ supplied: key }).forwarded, true);
  assert.equal(authorize({ supplied: key, method: 'POST', path: '/matches/id/approve' }).forwarded, true);
});
