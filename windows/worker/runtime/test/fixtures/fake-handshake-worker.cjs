const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const slskPath = require.resolve('../../slsk');
class FakeSlsk {
  constructor() { this.client = {}; }
  async download(artist, title, preference, directory, onTemporaryFile) {
    const temporary = path.join(directory, `.Song.mp3.${crypto.randomUUID()}.partial`);
    await onTemporaryFile(temporary);
    fs.writeFileSync(temporary, 'incomplete fixture');
    await new Promise(() => {});
  }
}
require.cache[slskPath] = { id: slskPath, filename: slskPath, loaded: true, exports: FakeSlsk };
require('../../soulseek-worker');
