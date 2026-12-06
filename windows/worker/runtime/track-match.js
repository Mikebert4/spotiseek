const path = require('node:path');
const { latinFold } = require('./latin-aliases');
const formats = new Set(['.mp3', '.flac', '.m4a', '.aiff']);
const normalise = value => String(value || '').normalize('NFKD').replace(/\p{M}/gu, '').toLowerCase()
  .replace(/[’'`]/g, '').replace(/&/g, ' and ').replace(/[^\p{L}\p{N}]+/gu, ' ').trim().replace(/\s+/g, ' ');
const words = value => normalise(value).split(' ').filter(Boolean);
const basename = file => String(file || '').split(/[\\/]/).pop();
const sourceKey = source => `${String(source.user || '').toLowerCase()}|${String(source.file || '').toLowerCase()}`;
const signature = source => `${normalise(basename(source.file))}|${source.size}|${Math.round(source.duration || 0)}`;
// Keep persisted names, source keys and signatures stable. These alternatives
// apply only when searching/comparing, including existing rejection records.
const matchText = value => normalise(latinFold(value));
const sameSignature = (left, right) => typeof left === 'string' && typeof right === 'string' && latinFold(left) === latinFold(right);
const benign = /\b(remaster(?:ed)?|anniversary|deluxe|original (?:mix|version)|album version|\d{2,3}\s?kbps|flac|mp3|lossless|vinyl|cd rip)\b/i;
const versionPattern = /\b(remix|rework|mix|live|acoustic|instrumental|karaoke|cover|demo|radio edit|edit|extended|sped up|speed up|slowed|nightcore|mashup|re recorded|rerecorded|mono|stereo|clean)\b/i;

function versionTags(text) {
  const value = normalise(text);
  const tags = [];
  for (const [name, pattern] of Object.entries({ remix: /\b(remix|rework)\b/, live: /\blive\b/, acoustic: /\bacoustic\b/,
    instrumental: /\binstrumental\b/, karaoke: /\bkaraoke\b/, cover: /\bcover\b/, demo: /\bdemo\b/,
    edit: /\b(?:radio )?edit\b/, extended: /\bextended\b/, speed: /\b(sped up|speed up|nightcore)\b/,
    slowed: /\bslowed\b/, mashup: /\bmashup\b/, rerecorded: /\b(re recorded|rerecorded)\b/, clean: /\bclean\b/ })) {
    if (pattern.test(value)) tags.push(name);
  }
  if (/\bmix\b/.test(value) && !/\boriginal mix\b/.test(value)) tags.push('mix');
  return tags;
}

function titleParts(value) {
  let variants = [];
  let core = String(value || '').replace(/\([^)]*\b(?:feat\.?|ft\.?)\s+[^)]*\)/gi, ' ')
    .replace(/\s+\b(?:feat\.?|ft\.?)\s+.*$/i, '');
  core = core.replace(/[([]([^\])]+)[\])]/g, (whole, inside) => {
    if (versionPattern.test(inside) && !/\boriginal (?:mix|version)\b/i.test(inside)) { variants.push(inside); return ' '; }
    return benign.test(inside) || /^\s*(?:\d{4}|\d{2,3}\s*bpm)\s*$/i.test(inside) ? ' ' : whole;
  });
  core = core.replace(/\s[-–—]\s(.+)$/, (whole, suffix) => {
    if (versionPattern.test(suffix) && !/\boriginal (?:mix|version)\b/i.test(suffix)) { variants.push(suffix); return ' '; }
    return benign.test(suffix) ? ' ' : whole;
  });
  core = core.replace(/\s+(original mix|radio edit|extended mix|live|acoustic|instrumental|remix|remastered(?: \d{4})?)\s*$/i, (whole, suffix) => {
    if (!benign.test(suffix)) variants.push(suffix);
    return ' ';
  });
  return { core: normalise(core), tags: versionTags(variants.join(' ')), variants: normalise(variants.join(' ')) };
}

function similarity(a, b) {
  if (a === b) return 1;
  if (!a || !b) return 0;
  a = a.slice(0, 240); b = b.slice(0, 240);
  let row = Array.from({ length: b.length + 1 }, (_, i) => i);
  for (let i = 1; i <= a.length; i++) {
    const next = [i];
    for (let j = 1; j <= b.length; j++) next[j] = Math.min(next[j - 1] + 1, row[j] + 1, row[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
    row = next;
  }
  const edit = 1 - row[b.length] / Math.max(a.length, b.length);
  const aw = new Set(words(a)), bw = new Set(words(b));
  const common = [...aw].filter(word => bw.has(word)).length;
  return Math.max(edit, 2 * common / (aw.size + bw.size));
}

function scoreCandidate(source, track, feedback = {}) {
  const fileType = path.extname(basename(source.file)).toLowerCase();
  const reject = reason => ({ source, score: 0, eligible: false, reason });
  if (!formats.has(fileType) || typeof source.user !== 'string' || !source.user || typeof source.file !== 'string' || source.file.length > 1500 || !Number.isSafeInteger(Number(source.size)) || Number(source.size) <= 0) return reject('Unsupported or incomplete source details');
  if ((feedback.rejected || []).some(item => item.key === sourceKey(source) || sameSignature(item.signature, signature(source)))) return reject('Previously marked as the wrong version');
  const primary = normalise(track.artist);
  const primaryAliases = [primary, primary.replace(/^the /, '')].filter(Boolean);
  const full = ` ${normalise(source.file)} `;
  const originalArtistMatch = !!primary && primaryAliases.some(alias => full.includes(` ${alias} `));
  const foldedFull = ` ${matchText(source.file)} `;
  const artistMatch = originalArtistMatch || !!primary && primaryAliases.some(alias => foldedFull.includes(` ${matchText(alias)} `));
  if (!artistMatch) return reject('Artist is not confirmed in the filename or folders');
  let characterAlias = !originalArtistMatch;
  let candidateTitle = basename(source.file).replace(/\.[^.]+$/, '').replace(/^\s*(?:\d{1,2}[-_. ]+){1,2}(?=\D)/, '');
  // Remove only a known artist credit, not arbitrary words from the song title.
  const artists = [...new Set([...primaryAliases, ...(track.artists || [])].flatMap(value => [normalise(value), matchText(value)]))].filter(Boolean).sort((a, b) => b.length - a.length);
  const sections = candidateTitle.split(/\s[-–—]\s/);
  if (artists.includes(normalise(sections[0])) || artists.includes(matchText(sections[0]))) sections.shift();
  if (sections.length > 1 && (artists.includes(normalise(sections[sections.length - 1])) || artists.includes(matchText(sections[sections.length - 1])))) sections.pop();
  candidateTitle = sections.join(' - ');
  let candidate = titleParts(candidateTitle);
  const stripArtist = core => {
    for (const artist of artists) {
      if (core.startsWith(artist + ' ')) core = core.slice(artist.length + 1);
      else if (core.endsWith(' ' + artist)) core = core.slice(0, -artist.length - 1);
    }
    return core.replace(/^\d{1,2} (?=\D)/, '');
  };
  const originalCandidateCore = stripArtist(candidate.core);
  candidate.core = stripArtist(matchText(candidate.core));
  const expected = titleParts(track.title);
  const originalExpectedCore = expected.core;
  expected.core = matchText(expected.core);
  if (originalExpectedCore !== originalCandidateCore && (expected.core !== originalExpectedCore || candidate.core !== originalCandidateCore)) characterAlias = true;
  if (!candidate.core || !expected.core) return reject('No usable song title');
  if (candidate.tags.some(tag => !expected.tags.includes(tag))) return reject('Different recording version');
  const unconfirmedVersion = expected.tags.some(tag => !candidate.tags.includes(tag));
  if (!unconfirmedVersion && (expected.tags.includes('remix') || expected.tags.includes('mix'))) {
    const names = value => words(value).filter(word => !['remix', 'mix', 'rework', 'version', 'the', 'a'].includes(word));
    const targetNames = names(matchText(expected.variants)), candidateNames = names(matchText(candidate.variants));
    if (targetNames.length && (targetNames.some(word => !candidateNames.includes(word)) || candidateNames.some(word => !targetNames.includes(word)))) return reject('Different named remix');
    if (expected.variants !== candidate.variants && (matchText(expected.variants) !== expected.variants || matchText(candidate.variants) !== candidate.variants)) characterAlias = true;
  }
  const expectedNumbers = words(expected.core).filter(word => /^\d+$/.test(word)).join(' ');
  const actualNumbers = words(candidate.core).filter(word => /^\d+$/.test(word)).join(' ');
  if (expectedNumbers !== actualNumbers) return reject('Different title number');
  const titleScore = similarity(expected.core, candidate.core);
  const seconds = Number(source.duration), targetSeconds = Number(track.durationMs) / 1000;
  const hasDuration = seconds > 0 && targetSeconds > 0;
  const difference = hasDuration ? Math.abs(seconds - targetSeconds) : null;
  if (hasDuration && difference > Math.max(12, targetSeconds * 0.08)) return reject('Duration differs too much from Spotify');
  const closeDuration = hasDuration && difference <= Math.max(3, targetSeconds * 0.02);
  let score = Math.round(60 * titleScore + 25 + (hasDuration ? Math.max(0, 15 * (1 - difference / Math.max(12, targetSeconds * 0.08))) : 8));
  // Short/common titles need exact agreement; fuzzy or poorly timed matches are
  // reviewable but cannot cross the automatic threshold without corroboration.
  if (expected.core.length <= 5 && titleScore < 1) score = Math.min(score, 74);
  if (titleScore < 0.82) score = Math.min(score, 74);
  if (titleScore < 0.97 && !closeDuration) score = Math.min(score, 89);
  if (titleScore < 0.92) score = Math.min(score, 89);
  if (hasDuration && !closeDuration) score = Math.min(score, 89);
  if (unconfirmedVersion) score = Math.min(score, 89);
  if (characterAlias && !closeDuration) score = Math.min(score, 89);
  const albumMatch = track.album && matchText(source.file).includes(matchText(track.album));
  const endorsed = (feedback.accepted || []).some(item => sameSignature(item.signature, signature(source)));
  return { source: { ...source, fileType }, score: Math.max(0, Math.min(100, score)), eligible: score >= 75,
    reason: `${titleScore === 1 ? 'Exact' : 'Similar'} title; artist confirmed; ${hasDuration ? `duration differs by ${difference.toFixed(1)}s` : 'duration unavailable'}${characterAlias ? '; common Latin spelling equivalent' : ''}${unconfirmedVersion ? '; requested version is not labelled' : ''}`,
    durationDifference: difference, albumMatch: !!albumMatch, endorsed, titleScore, characterAlias };
}

function rankScoredCandidates(results, track, preference, feedback, unavailable = () => false) {
  return results.filter(result => !unavailable(result)).map(result => scoreCandidate(result, track, feedback)).filter(item => item.score > 0)
    .sort((a, b) => b.score - a.score || Number(!!a.characterAlias) - Number(!!b.characterAlias) || Number(b.source.slots === true) - Number(a.source.slots === true)
      || Number(b.source.fileType === preference) - Number(a.source.fileType === preference) || Number(b.endorsed) - Number(a.endorsed)
      || Number(b.albumMatch) - Number(a.albumMatch) || Math.min(Number(b.source.speed) || 0, 100000000) - Math.min(Number(a.source.speed) || 0, 100000000));
}

function rankCandidates(results, track, preference, feedback, unavailable = () => false) {
  return rankScoredCandidates(results, track, preference, feedback, unavailable).filter(item => item.eligible);
}

function rankReviewCandidates(results, track, preference, feedback, unavailable = () => false, minimumScore = 60) {
  return rankScoredCandidates(results, track, preference, feedback, unavailable).filter(item => item.score >= minimumScore);
}

module.exports = { normalise, basename, titleParts, similarity, sourceKey, signature, scoreCandidate, rankCandidates, rankReviewCandidates };
