const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { scoreCandidate, rankCandidates, rankReviewCandidates, sourceKey } = require('../track-match');
const { TrackSearch, queriesFor } = require('./fixtures/unpaced-search.cjs');
const { MatchMemory } = require('../match-memory');
const track = { artist: 'Massive Attack', title: 'Teardrop', durationMs: 330000, album: 'Mezzanine' };
const source = (file = 'Massive Attack - Teardrop.mp3', extra = {}) => ({ user: 'Peer', file, size: 100, slots: true, speed: 100, duration: 330, ...extra });
const context = () => ({ results: null, excludedPeers: new Set(), lastError: null });
const find = (searcher, target = track, options = {}) => searcher.find({ track: target, preference: '.mp3', busy: new Set(), context: context(), ...options });

test('a labelled corpus keeps ordinary spelling, punctuation, track numbers, folder artists and remasters automatic', () => {
  const fixtures = [
    [track, source()],
    [track, source('@@music\\Massive Attack\\Mezzanine\\03 - Teardrop.flac')],
    [track, source('Massive Attack - Teardrop (2018 Remaster) [320 kbps].MP3')],
    [{ artist: 'Beyoncé', title: 'Déjà Vu', durationMs: 240000 }, source('Beyonce - Deja Vu.mp3', { duration: 240 })],
    [{ artist: 'Oasis', title: 'Live Forever', durationMs: 276000 }, source('Oasis - Live Forever.mp3', { duration: 276 })],
    [{ artist: 'The Beatles', title: 'Help!', durationMs: 138000 }, source('Beatles - Help.mp3', { duration: 138 })],
    [{ artist: 'Smashing Pumpkins', title: '1979', durationMs: 266000 }, source('Smashing Pumpkins - 1979.mp3', { duration: 266 })],
    [{ artist: 'Artist', title: "Don't Stop (feat. Guest)", durationMs: 200000 }, source('Artist - Dont Stop.mp3', { duration: 200 })],
    [{ artist: 'Artist', title: 'Wonderful Tonight', durationMs: 210000 }, source('Artist - Wonderfull Tonight.mp3', { duration: 210 })],
  ];
  for (const [target, candidate] of fixtures) assert.ok(scoreCandidate(candidate, target).score >= 90, candidate.file + ': ' + JSON.stringify(scoreCandidate(candidate, target)));
});

test('wrong artists, incompatible versions, named remixes, title numbers and large duration differences are blocked', () => {
  const wrong = [source('Other Artist - Teardrop.mp3'), source('Massive Attack - Teardrop (Live).mp3'), source('Massive Attack - Teardrop (Karaoke).mp3'),
    source('Massive Attack - Teardrop (Extended Mix).mp3'), source('Massive Attack - Teardrop (Sped Up).mp3'), source('Massive Attack - Teardrop 2.mp3'), source(undefined, { duration: 200 })];
  for (const candidate of wrong) assert.equal(scoreCandidate(candidate, track).eligible, false, candidate.file);
  const remix = { artist: 'Artist', title: 'Song (Alice Remix)', durationMs: 200000 };
  assert.equal(scoreCandidate(source('Artist - Song (Bob Remix).mp3', { duration: 200 }), remix).eligible, false);
});

test('a moderate typo, missing requested version and marginal duration become review candidates, not automatic downloads', () => {
  const typo = scoreCandidate(source('Massive Attack - Teardropx.mp3', { duration: undefined }), track);
  assert.ok(typo.score >= 75 && typo.score < 90);
  const missingVersion = scoreCandidate(source('Massive Attack - Teardrop.mp3'), { ...track, title: 'Teardrop - Radio Edit' });
  assert.equal(missingVersion.score, 89);
  const duration = scoreCandidate(source(undefined, { duration: 342 }), track);
  assert.ok(duration.score >= 75 && duration.score < 90);
  assert.ok(scoreCandidate(source('MGMT - Kidz.mp3', { duration: 300 }), { artist: 'MGMT', title: 'Kids', durationMs: 300000 }).score < 75);
});

test('preferred format is respected ahead of advertised speed once identity scores agree', () => {
  const results = [source('Massive Attack - Teardrop.flac', { speed: 999999999 }), source(undefined, { speed: 1 })];
  assert.equal(rankCandidates(results, track, '.mp3', {})[0].source.fileType, '.mp3');
});

test('artist-only searching can discover a high-confidence file and an exact first pass stops immediately', async () => {
  let queries = [];
  const native = { search({ req }, cb) { queries.push(req); cb(null, req === 'massive attack' ? [source('Massive Attack\\Mezzanine\\03 Teardrop.mp3')] : []); } };
  const searcher = new TrackSearch(native, { scale: 0.001 });
  const found = await find(searcher);
  assert.ok(found.match.score >= 90); assert.ok(queries.includes('massive attack'));
  queries = [];
  const quick = new TrackSearch({ search({ req }, cb) { queries.push(req); cb(null, [source()]); } });
  await find(quick); assert.equal(queries.length, 1);
});

test('remix-aware planning keeps the literal query first and adds a version-aware fallback', () => {
  const plans = queriesFor({ artist: 'Luca Testa', title: 'Last Christmas - Hardstyle Remix' });
  assert.equal(plans[0].query, 'Luca Testa Last Christmas - Hardstyle Remix');
  assert.ok(plans.some(plan => /hardstyle remix/i.test(plan.query)));
});

test('lower-confidence artist-confirmed results are retained for review instead of becoming not found', async () => {
  const candidate = source('Massive Attack - Teardr.mp3', { duration: undefined });
  const scored = rankReviewCandidates([candidate], track, '.mp3', {});
  assert.ok(scored[0].score >= 60 && scored[0].score < 75);
  const searcher = new TrackSearch({ search(opts, cb) { cb(null, [candidate]); } }, { scale: 0.001 });
  const review = await find(searcher);
  assert.equal(review.selected, undefined); assert.equal(review.reviewOnly, true);
  assert.equal(review.candidates[0].source.file, candidate.file);
});

test('75-89 scores return suggestions without opening a file transfer; only the explicitly approved source can bypass 90', async () => {
  const candidate = source('Massive Attack - Teardropx.mp3', { duration: undefined });
  const searcher = new TrackSearch({ search(opts, cb) { cb(null, [candidate]); } }, { scale: 0.001 });
  const review = await find(searcher);
  assert.ok(review.candidates[0].score >= 75 && review.candidates[0].score < 90); assert.equal(review.selected, undefined);
  const approved = await find(searcher, track, { approvedSource: candidate });
  assert.equal(sourceKey(approved.selected), sourceKey(candidate));
  const other = await find(searcher, track, { approvedSource: source('Other.mp3') });
  assert.equal(other.selected, undefined);
});

test('busy peers are explained and rejected filenames are excluded across different peers', async () => {
  const searcher = new TrackSearch({ search(opts, cb) { cb(null, [source(undefined, { slots: false })]); } }, { scale: 0.001 });
  await assert.rejects(find(searcher), error => error.code === 'PEERS_BUSY');
  const memory = new MatchMemory(path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-match-')), 'memory.json'));
  memory.remember('uri', source(), false);
  assert.equal(scoreCandidate(source(undefined, { user: 'Another Peer' }), { ...track, feedback: undefined }, memory.feedback('uri')).eligible, false);
  assert.equal(scoreCandidate(source(), { ...track }, memory.feedback('another-uri')).eligible, true);
});

test('shared artist searches are deduplicated and cache size and query concurrency remain bounded', async () => {
  let active = 0, maximum = 0, artistSearches = 0;
  const searcher = new TrackSearch({ search({ req }, cb) { active++; maximum = Math.max(maximum, active); if (req === 'massive attack') artistSearches++;
    setTimeout(() => { active--; cb(null, req === 'massive attack' ? Array.from({ length: 5 }, (_, i) => source(`Massive Attack - Track ${i}.mp3`)) : []); }, 2); } },
  { concurrency: 2, maxQueries: 5, maxCachedResults: 20, scale: 0.01 });
  await Promise.all(Array.from({ length: 5 }, (_, i) => find(searcher, { ...track, title: `Track ${i}` })));
  assert.ok(maximum <= 2); assert.equal(artistSearches, 1); assert.ok(searcher.cache.size <= 5);
  assert.ok([...searcher.cache.values()].reduce((sum, entry) => sum + entry.results.length, 0) <= 20);
});

test('cancellation stops the query plan promptly and leaves no new file or continued fallback searches', async () => {
  let calls = 0;
  const searcher = new TrackSearch({ search(opts, cb) { calls++; setTimeout(() => cb(null, []), 20); } }, { scale: 0.01 });
  const controller = new AbortController(); const result = find(searcher, track, { signal: controller.signal }); controller.abort();
  await assert.rejects(result, error => error.code === 'CANCELLED'); await new Promise(resolve => setTimeout(resolve, 25));
  assert.equal(calls, 1);
});

test('a cancelled song waiting for a search slot does not launch a later network query', async () => {
  const calls = [];
  const searcher = new TrackSearch({ search({ req }, cb) { calls.push(req); setTimeout(() => cb(null, [source()]), 20); } }, { concurrency: 1 });
  const first = find(searcher); const controller = new AbortController();
  const second = find(searcher, { artist: 'Other Artist', title: 'Other Song' }, { signal: controller.signal }); controller.abort();
  await assert.rejects(second, error => error.code === 'CANCELLED'); await first; await new Promise(resolve => setTimeout(resolve, 5));
  assert.equal(calls.length, 1); assert.equal(searcher.queue.length, 0);
});

test('review decisions and unfinished reviews survive a reload without lowering confidence thresholds', () => {
  const filename = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-review-store-')), 'matches.json');
  let memory = new MatchMemory(filename);
  const review = memory.addReview({ track: { ...track, uri: 'uri' }, preference: '.mp3', directory: 'fixture', playlistId: 'p', playlistName: 'P' }, [{ source: source(), score: 85, reason: 'Fixture' }]);
  memory.remember('uri', source(), true); memory = new MatchMemory(filename);
  assert.equal(memory.reviews()[0].id, review.id); assert.equal(memory.feedback('uri').accepted.length, 1);
  const uncertain = scoreCandidate(source(undefined, { duration: 342 }), track, memory.feedback('uri'));
  assert.ok(uncertain.score < 90); memory.removeReview(review.id); assert.equal(new MatchMemory(filename).reviews().length, 0);
  assert.ok(queriesFor(track).length <= 5);
});

test('duration and bitrate survive the actual installed protocol parser without editing the dependency', () => {
  const factory = require('slsk-client/lib/message-factory');
  const Message = require('slsk-client/lib/message');
  const { installSearchMetadata, enrich } = require('../search-metadata');
  const dependencyFile = require.resolve('slsk-client/lib/message-factory');
  const before = fs.readFileSync(dependencyFile);
  installSearchMetadata();
  const packet = new Message().str('Peer').rawHexStr('01020304').int32(1).int8(1).str('Artist - Song.flac')
    .int32(123456).int32(0).str('flac').int32(3).int32(1).int32(201).int32(4).int32(44100).int32(5).int32(16).int8(1).int32(1000);
  const result = factory.from.peer.fileSearchResult(packet.data);
  const publicResult = { user: result.files[0].user, file: result.files[0].file, size: result.files[0].size };
  assert.equal(enrich(publicResult).duration, 201); assert.equal(enrich(publicResult).bitrate, undefined);
  assert.equal(enrich({ ...publicResult, size: 1 }).duration, undefined); assert.deepEqual(fs.readFileSync(dependencyFile), before);
});

test('only the review being followed up can be replaced, and a failed save keeps it intact', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-review-replacement-'));
  const filename = path.join(root, 'memory.json');
  try {
    const memory = new MatchMemory(filename);
    const context = { track: { ...track, uri: 'replacement-fixture' }, preference: '.mp3', directory: root };
    const original = memory.addReview(context, [{ source: source(), score: 81 }]);
    const candidates = [{ source: source(), score: 87 }];
    assert.equal(memory.addReview(context, candidates, 'stale-review').id, original.id);
    const save = memory.save.bind(memory);
    memory.save = () => { throw new Error('Synthetic persistence failure'); };
    assert.throws(() => memory.addReview(context, candidates, original.id), /Synthetic persistence failure/);
    assert.equal(memory.reviews()[0].id, original.id);
    assert.equal(new MatchMemory(filename).reviews()[0].id, original.id);
    memory.save = save;
    const replaced = memory.addReview(context, candidates, original.id);
    assert.notEqual(replaced.id, original.id);
    assert.deepEqual(new MatchMemory(filename).reviews().map(review => review.id), [replaced.id]);
  } finally {
    if (fs.existsSync(filename)) fs.unlinkSync(filename);
    fs.rmdirSync(root);
  }
});

test('a failed decision save keeps the original in-memory feedback and review queue', () => {
  const memory = new MatchMemory(path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'spotifyseek-save-failure-')), 'memory.json'));
  const review = memory.addReview({ track: { ...track, uri: 'uri' }, preference: '.mp3', directory: 'fixture' }, [{ source: source(), score: 85 }]);
  memory.save = () => { throw new Error('Disk full'); };
  assert.throws(() => memory.remember('uri', source(), false), /Disk full/); assert.equal(memory.feedback('uri').rejected.length, 0);
  assert.throws(() => memory.removeReview(review.id), /Disk full/); assert.equal(memory.reviews()[0].id, review.id);
});
