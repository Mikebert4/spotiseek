const entries = new Map();
let installed = false;
const key = result => `${result.user}|${result.file}|${result.size}`;
function installSearchMetadata() {
  if (installed) return;
  const factory = require('slsk-client/lib/message-factory');
  const parse = factory.from.peer.fileSearchResult;
  factory.from.peer.fileSearchResult = function(...args) {
    const result = parse.apply(this, args);
    for (const file of result.files) {
      entries.delete(key(file));
      entries.set(key(file), { duration: Number(file.attribs[1]) || undefined, bitrate: Number(file.attribs[0]) || undefined, expires: Date.now() + 120000 });
    }
    while (entries.size > 20000) entries.delete(entries.keys().next().value);
    return result;
  };
  installed = true;
}
function enrich(result) {
  const entry = entries.get(key(result));
  return entry && entry.expires > Date.now() ? { ...result, duration: entry.duration, bitrate: entry.bitrate } : result;
}
module.exports = { installSearchMetadata, enrich };
