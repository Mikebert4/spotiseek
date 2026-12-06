const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { latinFold } = require('../latin-aliases');
const { normalise, sourceKey, signature, scoreCandidate, rankCandidates } = require('../track-match');
const { TrackSearch, queriesFor } = require('./fixtures/unpaced-search.cjs');
const { downloadSong } = require('../download-session');
const target = { artist: 'LUCØ', title: 'Superstar', album: 'Superstar', durationMs: 200000 };
const source = (file = 'LUCO - Superstar.mp3', extra = {}) => ({ user: 'Fixture peer', file, size: 100, slots: true, duration: 200, speed: 100, ...extra });
const find = (searcher, track = target) => searcher.find({ track, preference: '.mp3', busy: new Set(), context: { excludedPeers: new Set() } });

test('the exact original query comes first, followed by bounded, distinct ASCII alternatives', () => {
  const plans = queriesFor(target);
  assert.equal(plans[0].query, 'LUCØ Superstar'); assert.equal(plans[0].kind, 'Artist and title');
  assert.equal(plans[1].query, 'luco superstar');
  assert.ok(plans.findIndex(plan => plan.query === 'lucø') < plans.findIndex(plan => plan.query === 'luco'));
  assert.equal(new Set(plans.map(plan => plan.query.toLowerCase())).size, plans.length); assert.ok(plans.length <= 6);
  const original = { artist: 'LUCØ & Guest', title: 'Søng! (Original Mix)', album: 'Søng Album' };
  assert.equal(queriesFor(original)[0].query, 'LUCØ & Guest Søng! (Original Mix)');
  assert.ok(queriesFor(original).length <= 6);
});

test('a suitable exact result ends searching before any mapped query is issued', async () => {
  const requested = [];
  const searcher = new TrackSearch({ search({ req }, cb) { requested.push(req); cb(null, [source('LUCØ - Superstar.mp3')]); } });
  const result = await find(searcher); assert.equal(result.selected.file, 'LUCØ - Superstar.mp3'); assert.deepEqual(requested, ['LUCØ Superstar']);
});

test('LUCØ discovers an ASCII result only after the exact request is checked', async () => {
  const requested = [];
  const searcher = new TrackSearch({ search({ req }, cb) { requested.push(req); cb(null, req === 'luco superstar' ? [source()] : []); } });
  const result = await find(searcher);
  assert.deepEqual(requested, ['LUCØ Superstar', 'luco superstar']); assert.ok(result.match.score >= 90);
  assert.equal(result.match.characterAlias, true); assert.match(result.match.reason, /Latin spelling equivalent/);
});

test('an ASCII artist catalogue can find a differently labelled track after both title searches miss', async () => {
  const requested = [];
  const searcher = new TrackSearch({ search({ req }, cb) { requested.push(req); cb(null, req === 'luco' ? [source('@@Music\\LUCO\\Singles\\03 Superstar.mp3')] : []); } });
  assert.ok((await find(searcher)).selected);
  assert.ok(requested.indexOf('LUCØ Superstar') < requested.indexOf('luco superstar'));
  assert.ok(requested.indexOf('lucø') < requested.indexOf('luco'));
});

test('common Latin letters match in both directions, while original metadata and filenames stay intact', () => {
  for (const [original, ascii] of [['LUCØ', 'LUCO'], ['Łódź', 'Lodz'], ['ÆON', 'AEON'], ['ŒUVRE', 'OEUVRE'], ['Straße', 'Strasse'],
    ['Đorđe', 'Dorde'], ['Ðawn', 'Dawn'], ['Þorn', 'Thorn'], ['Ħaze', 'Haze'], ['ıstanbul', 'istanbul'], ['Ŋame', 'Name'], ['Ŧone', 'Tone']]) {
    for (const [artist, credit] of [[original, ascii], [ascii, original]]) {
      const track = { ...target, artist }; const resultSource = source(`${credit} - Superstar.mp3`);
      const before = JSON.stringify({ track, resultSource }); const scored = scoreCandidate(resultSource, track);
      assert.ok(scored.score >= 90, `${artist} vs ${credit}: ${scored.reason}`);
      assert.equal(JSON.stringify({ track, resultSource }), before); assert.equal(scored.source.file, resultSource.file);
    }
  }
});

test('special letters in titles and named remixes work without allowing another version or title number', () => {
  assert.ok(scoreCandidate(source('LUCØ - Smor.mp3'), { ...target, title: 'Smør' }).score >= 90);
  assert.ok(scoreCandidate(source('LUCO - Superstar (BOB Remix).mp3'), { ...target, title: 'Superstar (BØB Remix)' }).score >= 90);
  assert.equal(scoreCandidate(source('LUCO - Superstar (BILL Remix).mp3'), { ...target, title: 'Superstar (BØB Remix)' }).eligible, false);
  assert.equal(scoreCandidate(source('LUCO - Superstar (Live).mp3'), target).eligible, false);
  assert.equal(scoreCandidate(source('LUCO - Superstar 2.mp3'), { ...target, title: 'Superstar 1' }).eligible, false);
});

test('unrelated artists and cross-script lookalikes are not mapped together', () => {
  assert.equal(scoreCandidate(source('LUCA - Superstar.mp3'), target).eligible, false);
  assert.equal(scoreCandidate(source('LUCО - Superstar.mp3'), target).eligible, false); // Cyrillic O
  assert.equal(latinFold('Радио 東京 Ελληνικά'), 'Радио 東京 Ελληνικά');
  assert.equal(scoreCandidate(source('Radio - Superstar.mp3'), { ...target, artist: 'Радио' }).eligible, false);
  assert.equal(scoreCandidate(source('LUCØlogical - Superstar.mp3'), target).eligible, false);
});

test('mapped names need close duration for automatic download, and large duration errors still reject', () => {
  const unknown = scoreCandidate(source(undefined, { duration: undefined }), target);
  assert.equal(unknown.eligible, true); assert.ok(unknown.score >= 75 && unknown.score < 90);
  assert.ok(scoreCandidate(source(undefined, { duration: 206 }), target).score < 90);
  assert.equal(scoreCandidate(source(undefined, { duration: 240 }), target).eligible, false);
  const literal = scoreCandidate(source('LUCØ - Superstar.mp3', { duration: undefined }), target);
  assert.ok(literal.score >= 90); assert.equal(literal.characterAlias, false);
});

test('literal spelling wins over a faster alias source when confidence is equal', () => {
  const candidates = [source(undefined, { speed: 1000000 }), source('LUCØ - Superstar.mp3', { speed: 1 })];
  const ranked = rankCandidates(candidates, target, '.mp3'); assert.equal(ranked[0].source.file, 'LUCØ - Superstar.mp3');
});

test('persisted source keys and signatures stay compatible and old rejections cover equivalent spellings', () => {
  const old = source('LUCØ - Superstar.mp3');
  assert.equal(normalise('LUCØ'), 'lucø');
  assert.equal(sourceKey(old), 'fixture peer|lucø - superstar.mp3');
  assert.equal(signature(old), 'lucø superstar mp3|100|200');
  const feedback = { rejected: [{ key: 'older peer|lucø - superstar.mp3', signature: 'lucø superstar mp3|100|200' }] };
  assert.equal(scoreCandidate(source(), target, feedback).eligible, false);
  assert.equal(scoreCandidate(source('LUCØ - Superstar.mp3', { user: 'Different peer' }), target, feedback).eligible, false);
});

test('a mapped result missing duration goes to review without creating a transfer or file', async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-alias-review-'));
  const native = { search(options, cb) { cb(null, [source(undefined, { duration: undefined })]); }, download() { assert.fail('An uncertain source was downloaded'); } };
  const result = await downloadSong({ client: native, searcher: new TrackSearch(native), busy: new Set(), artist: target.artist, title: target.title,
    preference: '.mp3', directory, options: { track: target } });
  assert.equal(result.status, 'needs review'); assert.ok(result.candidates[0].score < 90); assert.deepEqual(fs.readdirSync(directory), []);
});

test('a confirmed ASCII source downloads to the unchanged Unicode destination filename', async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-alias-name-')); const requested = [];
  const native = { search({ req }, cb) { requested.push(req); cb(null, req === 'luco superstar' ? [source()] : []); },
    download({ path: filename }, cb, stream) { fs.writeFileSync(filename, Buffer.alloc(100)); stream.push(Buffer.alloc(100)); cb(null); } };
  const result = await downloadSong({ client: native, searcher: new TrackSearch(native), busy: new Set(), artist: target.artist, title: target.title,
    preference: '.mp3', directory, options: { track: target } });
  assert.equal(result.status, 'downloaded'); assert.equal(path.basename(result.path), 'LUCØ - Superstar.mp3');
  assert.deepEqual(requested, ['LUCØ Superstar', 'luco superstar']); assert.deepEqual(fs.readdirSync(directory), ['LUCØ - Superstar.mp3']);
});
