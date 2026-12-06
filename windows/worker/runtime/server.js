const express = require("express");
const querystring = require("querystring");
const cors = require("cors");
const cookieParser = require("cookie-parser");
const got = require("got");
const symbols = require("log-symbols");
const chalk = require("chalk");
const { SoulseekWorkerClient } = require("./soulseek-worker-client");
const fs = require("fs");
const { getDownloadDirectory } = require("./download-paths");
const { DownloadHistory } = require("./download-history");
const { ServerStatus } = require("./server-status");
const { throwIfCancelled, abortable } = require("./cancellation");
const { SkippedSongs } = require("./skipped-songs");
const { DownloadSettings, chooseFolder } = require("./download-settings");
const { BatchRunner } = require("./batch-runner");
const { NativeRetrySelection, pageSize: retryPageSize } = require('./native-retry-selection');
const { setMaxListeners } = require("node:events");
const { getUploadStatus } = require("./upload-status");
const { MatchMemory, digest } = require('./match-memory');
const path = require('node:path');
const crypto = require('node:crypto');
const http = require('node:http');
const { QueryTickets } = require('./query-tickets');
const { sourceKey, signature } = require('./track-match');

const CLIENT_ID = process.env.SPOTIFY_CLIENT_ID;
const CLIENT_SECRET = process.env.SPOTIFY_CLIENT_SECRET;
const SLSK_USER = process.env.SLSK_USER;
const SLSK_PW = process.env.SLSK_PW;
const REDIRECT_URI = "http://127.0.0.1:8888/callback";
const DEFAULT_CLIENT_URL = "http://127.0.0.1:3000/";
const SCOPE =
  "playlist-read-private playlist-read-collaborative playlist-modify-public playlist-modify-private user-library-read";
const STATE_KEY = "spotify-auth-state";
const CLIENT_URL_KEY = "spotify-client-url";
const EXISTING_ACTIONS = ["copy", "skip", "download"];
const maxNativeBatches = 20;
const decisionId = /^[a-f0-9]{32}$/;
function validTrack(track) {
  return track && [track.uri, track.artist, track.title].every(value => typeof value === "string" && value.trim() && value.length <= 1000)
    && ['displayArtist', 'displayTitle', 'album'].every(key => track[key] === undefined || (typeof track[key] === 'string' && track[key].length <= 1000))
    && (track.artists === undefined || (Array.isArray(track.artists) && track.artists.length <= 20 && track.artists.every(value => typeof value === 'string' && value.length <= 1000)))
    && (track.durationMs === undefined || (Number.isFinite(track.durationMs) && track.durationMs >= 0 && track.durationMs <= 86400000));
}
function trackMetadata(track) {
  return { artist: track.displayArtist || track.artist, title: track.displayTitle || track.title,
    artists: track.artists || [], album: track.album || '', durationMs: track.durationMs || 0 };
}
function localOnly(req, res, next) {
  const origin = req.get("origin");
  if (origin && !["http://127.0.0.1:3000", "http://127.0.0.1:3001", "http://localhost:3000", "http://localhost:3001"].includes(origin)) {
    res.removeHeader("Access-Control-Allow-Origin");
    return res.status(403).json({ error: "Use the local SpotifySeek page for this action." });
  }
  res.set("Cache-Control", "no-store");
  return next();
}

function clientUrl(value) {
  try {
    const url = new URL(value);
    if (
      url.protocol === "http:" &&
      ["127.0.0.1", "localhost"].includes(url.hostname) &&
      ["3000", "3001"].includes(url.port) &&
      !url.username && !url.password
    ) {
      return url.origin + "/";
    }
  } catch (_) {}
  return DEFAULT_CLIENT_URL;
}

class Server {
  constructor({ status = new ServerStatus(), soulseekClient, downloadHistory, skippedSongs, downloadSettings, matchMemory, folderChooser = chooseFolder, downloadDirectoryFor, transferJournal, nativeSearchDecisions = false } = {}) {
    this.status = status;
    this.jobControls = new Map();
    this.downloadSettings = downloadSettings || new DownloadSettings();
    this.downloadDirectoryFor = downloadDirectoryFor || ((id, name) => getDownloadDirectory(id, name, this.downloadSettings.data.parentFolder));
    this.folderChooser = folderChooser;
    this.folderPickerOpen = false;
    this.authCode = null; // Granted after Spotify user approves access.
    this.access_token = null; // Exchanged for auth code. Needed for API calls.
    this.userId = null; // Spotify user ID
    this.failedDownloads = []; // Stores song IDs of failed downloads.
    this.downloadHistory = downloadHistory || new DownloadHistory();
    this.matchMemory = matchMemory || new MatchMemory();
    this.downloadHistory.matchMemory = this.matchMemory;
    this.matchActions = new Set();
    this.skippedSongs = skippedSongs || new SkippedSongs();
    this.listener = null;
    this.closeWorkerPipe = null;
    this.shuttingDown = false;
    this.shutdownPromise = null;
    this.nativeSearchDecisions = nativeSearchDecisions;
    this.nativeDecisionPollAt = 0;
    this.nativeBatchPasses = new Map();
    this.nativeRetrySelections = new Map();
    this.nativeLeaseTimer = null;
    this.queryTickets = null;

    if (!CLIENT_ID || !CLIENT_SECRET) {
      console.log(
        `Set Spotify client ID and secret first. See the README for further information.`
      );
    }

    this.slsk = soulseekClient || new SoulseekWorkerClient(SLSK_USER, SLSK_PW, {
      transferJournal, workerData: { nativeSearchDecisions }
    });
    if (this.slsk.on) this.slsk.on("log", entry => {
      const method = entry.level === "error" ? "error" : entry.level === "warn" ? "warn" : "log";
      console[method](entry.message);
    });
  }

  serveExpress(port = 8888, pipeSession = null) {
    let app = express();

    if (pipeSession) app.use(pipeSession.authorize);
    if (this.nativeSearchDecisions) {
      if (!pipeSession) throw new Error('Native search decisions require the private worker pipe.');
      app.use((req, res, next) => {
        if (req.method === 'POST' && /^\/(?:download|tracks\/wrong-version|matches\/[^/]+\/(?:approve|reject))$/.test(req.path)) {
          const error = this.nativeWorkError();
          if (error) return res.status(409).json({ error });
        }
        return next();
      });
    }
    app
      .use(express.static(__dirname + "/public"))
      .use(express.json({ limit: "10mb" }))
      .use(cors())
      .use(cookieParser());

    if (this.nativeSearchDecisions) {
      app.post('/native-decisions/poll', (req, res) => {
        if (this.shuttingDown) return res.status(503).json({ error: 'The worker is stopping.' });
        const { progress, batchPlans, retryPlans } = req.body || {};
        if (!Array.isArray(progress) || progress.length > 20 ||
            progress.some(item => !decisionId.test(item?.id) || item?.progress?.state !== 'searching') ||
            !Array.isArray(batchPlans) || batchPlans.length > maxNativeBatches ||
            batchPlans.some(plan => !decisionId.test(plan?.id) || !Number.isSafeInteger(plan?.from) || plan.from < 0 ||
              !Number.isInteger(plan.count) || plan.count < 1 || plan.count > 20 ||
              !Number.isInteger(plan.limit) || plan.limit < plan.count || plan.limit > 20) ||
            !Array.isArray(retryPlans) || retryPlans.length > maxNativeBatches ||
            retryPlans.some(plan => !decisionId.test(plan?.id) || !Number.isSafeInteger(plan?.from) || plan.from < 0 ||
              !Array.isArray(plan.indices) || plan.indices.length > retryPageSize ||
              plan.indices.some(index => !Number.isSafeInteger(index) || index < 0)))
          return res.status(400).json({ error: 'Invalid native decision status.' });
        this.renewNativeLease();
        for (const plan of batchPlans) this.nativeBatchPasses.get(plan.id)?.applyPlan?.(plan);
        for (const plan of retryPlans) this.nativeRetrySelections.get(plan.id)?.apply(plan);
        const batches = [...this.nativeBatchPasses].map(([id, runner]) => ({ id, ...runner.snapshot() }));
        const retryPages = [...this.nativeRetrySelections].map(([id, selection]) => ({ id, ...selection.snapshot() }))
          .filter(page => page.failures.length > 0);
        return res.json({ ...this.slsk.nativeDecisions(progress), batches, retryPages, queuedSearches: this.queuedSearches() });
      });
      app.put('/native-decisions/:id', (req, res) => {
        return this.slsk.answerNativeDecision(req.params.id, req.body)
          ? res.sendStatus(204) : res.sendStatus(404);
      });
      this.queryTickets = new QueryTickets((...args) => this.slsk.searchQuery(...args));
      app.put('/query-tickets/:id', (req, res) => {
        if (this.shuttingDown) return res.status(503).json({ error: 'The worker is stopping.' });
        let owner;
        if (req.body?.decisionId != null) {
          if (typeof req.body.decisionId !== 'string' || !decisionId.test(req.body.decisionId))
            return res.status(400).json({ error: 'Invalid match decision reference.' });
          owner = this.slsk.decisionSignal(req.body.decisionId);
          if (!owner) return res.status(404).json({ error: 'The matching request has ended.' });
        }
        const reply = this.queryTickets.start(req.params.id, req.body, owner);
        return res.status(reply.status).json(reply.value);
      });
      app.get('/query-tickets/:id', (req, res) => {
        const ticket = this.queryTickets.read(req.params.id);
        return ticket ? res.json(ticket) : res.status(404).json({ error: 'The worker no longer has this query.' });
      });
      app.delete('/query-tickets/:id', (req, res) => {
        this.queryTickets.remove(req.params.id);
        return res.sendStatus(204);
      });
    }

    app.get("/status", (req, res) => {
      const origin = req.get("origin");
      const allowedOrigins = ["http://127.0.0.1:3000", "http://127.0.0.1:3001", "http://localhost:3000", "http://localhost:3001"];
      if (origin && !allowedOrigins.includes(origin)) {
        res.removeHeader("Access-Control-Allow-Origin");
        return res.status(403).json({ error: "Status is available from the local SpotifySeek page only." });
      }
      if (origin) res.set("Access-Control-Allow-Origin", origin);
      else res.removeHeader("Access-Control-Allow-Origin");
      res.set("Vary", "Origin");
      res.set("Cache-Control", "no-store");
      return res.json({ ...this.status.snapshot(), uploads: getUploadStatus(), matchReviews: this.matchMemory.reviews(), skips: this.skippedSongs.snapshot(), settings: this.downloadSettings.snapshot(), worker: this.slsk.getStatus ? this.slsk.getStatus() : undefined });
    });

    app.get("/settings", localOnly, (req, res) => res.json(this.downloadSettings.snapshot()));
    app.put("/settings", localOnly, (req, res) => {
      try { return res.json(this.downloadSettings.update(req.body)); }
      catch (error) { return res.status(400).json({ error: error.message }); }
    });
    app.post("/settings/browse", localOnly, async (req, res) => {
      if (this.folderPickerOpen) return res.status(409).json({ error: "The folder picker is already open. Check your taskbar." });
      this.folderPickerOpen = true;
      try {
        const folder = await this.folderChooser(this.downloadSettings.data.parentFolder);
        return res.json(folder ? this.downloadSettings.set(folder) : { cancelled: true });
      } catch (error) { return res.status(400).json({ error: error.message }); }
      finally { this.folderPickerOpen = false; }
    });

    app.get("/skips", localOnly, (req, res) => res.json(this.skippedSongs.snapshot()));
    app.put("/skips", localOnly, async (req, res) => {
      let skips;
      try { skips = this.skippedSongs.set(req.body); }
      catch (error) { return res.status(error.code === "INVALID_TRACK" ? 400 : 500).json({ error: error.code === "INVALID_TRACK" ? error.message : "Could not save your skip choice. The song has not been stopped; try again." }); }
      const stopping = [];
      if (req.body.skipped) {
        for (const controller of this.jobControls.values()) {
          for (const current of controller.active.values()) if (current.uri === req.body.uri) {
            current.row.state = "skipping";
            current.controller.abort();
            if (this.slsk.waitForCancellation) stopping.push(this.slsk.waitForCancellation(current.controller.signal));
          }
        }
      }
      try { await Promise.all(stopping); }
      catch (_) { return res.status(500).json({ ...skips, error: "The skip choice is saved, but stopping the transfer could not be confirmed. Check the server messages." }); }
      return res.json(skips);
    });

    app.post("/playlist/preview", localOnly, (req, res) => {
      const { tracks, fileTypePreference, playlistId, playlistName, existingAction = "copy" } = req.body;
      if (!Array.isArray(tracks) || !tracks.every(validTrack) || !EXISTING_ACTIONS.includes(existingAction)) return res.status(400).json({ error: "A valid song list and existing-file choice are required." });
      try {
        const directory = this.downloadDirectoryFor(playlistId, playlistName);
        const rows = tracks.map((track, index) => {
          const known = this.downloadHistory.find(track.uri, fileTypePreference, directory, track.searchArtist || track.artist, track.searchTitle || track.title);
          const review = this.matchMemory.data.reviews.find(item => item.track.uri === track.uri && item.preference === fileTypePreference && item.directory === directory);
          return { ...track, id: String(index), state: known && known.rejected ? 'wrong_version' : known ? known.here ? "exists" : existingAction === "skip" ? "will_skip_local" : existingAction === "download" ? "ready" : "local_available" : review ? 'needs_review' : "ready",
            percent: known && known.here && !known.rejected ? 100 : null, match: known && known.match,
            fileRevision: known && known.here ? `${fs.statSync(known.path).size}:${fs.statSync(known.path).mtimeMs}` : undefined,
            message: known && known.rejected ? 'Previously marked as the wrong version. Preserve it and try another source.' : known ? known.here ? "Already in this playlist's folder." : `Known local file: ${require("path").basename(known.path)}` : review ? 'A possible match is waiting for your review.' : "" };
        });
        return res.json({ rows, directory });
      } catch (_) { return res.status(500).json({ error: "Could not check this playlist's local files." }); }
    });

    app.get("/login", (req, res) => {
      if (!CLIENT_ID || !CLIENT_SECRET) {
        return res.status(503).send("Spotify credentials are missing. Set SPOTIFY_CLIENT_ID and SPOTIFY_CLIENT_SECRET in the server terminal, then restart the server.");
      }
      let state = generateRandomString(16);
      const cookieOptions = { httpOnly: true, sameSite: "lax", maxAge: 10 * 60 * 1000 };
      res.cookie(STATE_KEY, state, cookieOptions);
      res.cookie(CLIENT_URL_KEY, clientUrl(req.query.returnTo), cookieOptions);

      res.redirect(
        "https://accounts.spotify.com/authorize?" +
          querystring.stringify({
            response_type: "code",
            client_id: CLIENT_ID,
            scope: SCOPE,
            redirect_uri: REDIRECT_URI,
            state: state,
          })
      );
    });

    app.post("/jobs/:id/cancel", async (req, res) => {
      const origin = req.get("origin");
      if (origin && !["http://127.0.0.1:3000", "http://127.0.0.1:3001", "http://localhost:3000", "http://localhost:3001"].includes(origin)) {
        res.removeHeader("Access-Control-Allow-Origin");
        return res.status(403).json({ error: "Cancel is available from the local SpotifySeek page only." });
      }
      const job = this.status.jobs.find(item => item.id === req.params.id);
      if (!job) return res.status(404).json({ error: "This batch is no longer available." });
      if (job.state === "cancelled") return res.json({ job });
      const controller = this.jobControls.get(job.id);
      if (!controller || !["running", "cancelling"].includes(job.state)) return res.status(409).json({ error: "This batch has already finished.", job });
      this.status.requestCancel(job);
      const transferSignals = [...controller.active.values()].map(current => current.controller.signal);
      controller.abort();
      try {
        if (this.slsk.waitForCancellation) await Promise.all(transferSignals.map(signal => this.slsk.waitForCancellation(signal)));
        return res.json({ job });
      } catch (_) {
        return res.status(500).json({ error: "Cancellation could not be confirmed. Check the server messages." });
      }
    });

    app.get("/callback", async (req, res) => {
      let authCode = req.query.code || null;
      let state = req.query.state || null;
      let storedState = req.cookies ? req.cookies[STATE_KEY] : null;
      const returnUrl = clientUrl(req.cookies && req.cookies[CLIENT_URL_KEY]);
      res.clearCookie(STATE_KEY);
      res.clearCookie(CLIENT_URL_KEY);

      if (state === null || state !== storedState) {
        return res.redirect(
          returnUrl + "#" +
            querystring.stringify({
              error: "state_mismatch",
            })
        );
      }
      if (req.query.error || !authCode) {
        return res.redirect(returnUrl + "#error=access_denied");
      }
      try {
        const tokens = await this.setAccessToken(authCode);
        return res.redirect(
          returnUrl + "#" +
            querystring.stringify({
              access_token: tokens.access_token,
              refresh_token: tokens.refresh_token,
            })
        );
      } catch (_) {
        return res.redirect(returnUrl + "#error=token_exchange_failed");
      }
    });

    const handleDownload = async (req, res, followup = null) => {
      const admissionError = this.nativeWorkError();
      if (admissionError) return res.status(409).json({ error: admissionError });
      if (!Array.isArray(req.body.tracks)) {
        return res.status(400).json("The download request must include a list of tracks.");
      }
      if (!req.body.tracks.every(validTrack)) {
        return res.status(400).json("Every track needs its Spotify reference, artist and title.");
      }
      const existingAction = req.body.existingAction || "copy";
      const parallelDownloads = req.body.parallelDownloads === undefined ? this.downloadSettings.data.parallelDownloads : req.body.parallelDownloads;
      if (!Number.isInteger(parallelDownloads) || parallelDownloads < 1 || parallelDownloads > 20) return res.status(400).json({ error: "Choose 1 to 20 simultaneous songs." });
      if (!EXISTING_ACTIONS.includes(existingAction)) return res.status(400).json({ error: "Choose Copy local file, Skip, or Download again." });
      const active = this.status.jobs.find(job => job.playlistId === req.body.playlistId && ["running", "cancelling"].includes(job.state));
      if (active && !followup) return res.status(409).json({ error: "This playlist already has a running batch. Wait for it or cancel it first.", job: active });
      let downloadDirectory;
      try {
        downloadDirectory = followup ? followup.directory : this.downloadDirectoryFor(req.body.playlistId, req.body.playlistName);
        fs.mkdirSync(downloadDirectory, { recursive: true });
      } catch (err) {
        return res.status(err.code === "INVALID_PLAYLIST" ? 400 : 500)
          .json(err.code === "INVALID_PLAYLIST" ? err.message : "Could not create the playlist download folder.");
      }
      this.failedDownloads = [];

      let clientMsg = `Downloading ${req.body.tracks.length} tracks to ${downloadDirectory}...`;

      let downloadCounter = 0;
      let successCounter = 0;

      let fileTypePreference = req.body.fileTypePreference;
      const job = this.status.startJob({
        playlistName: req.body.playlistName || (req.body.playlistId === "__liked_songs__" ? "Liked Songs" : "Downloads"),
        directory: downloadDirectory,
        total: req.body.tracks.length,
        tracks: req.body.tracks, playlistId: req.body.playlistId, fileTypePreference, existingAction,
      });
      const controller = new AbortController();
      setMaxListeners(64, controller.signal);
      controller.active = new Map();
      controller.finished = new Promise(resolve => { controller.finish = resolve; });
      job.requestedParallelDownloads = parallelDownloads;
      const adaptiveLimit = () => {
        const queued = this.queuedSearches();
        // The shared search queue controls network pacing independently of
        // transfer capacity. Apply backpressure when its backlog grows.
        if (queued >= 12) return Math.min(parallelDownloads, 8);
        if (queued >= 6) return Math.min(parallelDownloads, 10);
        return parallelDownloads;
      };
      job.parallelDownloads = this.nativeSearchDecisions ? parallelDownloads : adaptiveLimit();
      if (followup) job.followup = true;
      job.settingsRevision = this.downloadSettings.data.revision;
      const signal = controller.signal;
      this.jobControls.set(job.id, controller);
      const runner = new BatchRunner(req.body.tracks, parallelDownloads, { signal, getLimit: adaptiveLimit, onLimitChange: limit => { job.parallelDownloads = limit; }, onTail: () => {
        job.finishingAt = new Date().toISOString();
        this.status.log("info", `${job.playlistName}: only progressing extended downloads remain. Allowing their final 30-second finishing window.`, job.id);
        if (this.slsk.grantFinalGrace) for (const current of controller.active.values()) this.slsk.grantFinalGrace(current.controller.signal);
      } });
      res.json({ message: clientMsg, job });

      const processTrack = batchRunner => async (track, index, rowIndex) => {
          if (signal.aborted) return;
          let uri = track.uri;
          let artist = track.artist;
          let title = track.title;
          const row = job.tracks[rowIndex];
          const transfer = new AbortController();
          const cancelTransfer = () => transfer.abort();
          signal.addEventListener("abort", cancelTransfer, { once: true });
          controller.active.set(row.id, { controller: transfer, uri, row });
          const trackSignal = transfer.signal;
          this.status.beginTrack(job, row.artist, row.title, row);

          writeDownloadProgress(
            ++downloadCounter,
            req.body.tracks.length,
            artist,
            title
          );

          try {
            if (this.skippedSongs.has(uri)) {
              this.status.finishTrack(job, { status: "skipped by choice" }, null, row);
              return;
            }
            const work = this.downloadHistory.withTrack(uri, fileTypePreference, async () => {
              throwIfCancelled(trackSignal);
              let completed = this.downloadHistory.reuse(uri, fileTypePreference, downloadDirectory, existingAction, artist, title);
              const pendingReview = this.matchMemory.data.reviews.find(item => item.track.uri === uri && item.preference === fileTypePreference && item.directory === downloadDirectory);
              if (!completed && pendingReview && !followup) completed = { status: 'needs review', reviewId: pendingReview.id };
              if (!completed) {
                try {
                  completed = this.slsk.downloadWithSignal
                    ? await this.slsk.downloadWithSignal(trackSignal, artist, title, fileTypePreference, downloadDirectory,
                progress => { if (!trackSignal.aborted) { this.status.trackProgress(job, row, progress); batchRunner.update(index, progress); } }, existingAction,
                      { ...trackMetadata(track), feedback: this.matchMemory.feedback(uri), approvedSource: followup && followup.approvedSource })
                    : await this.slsk.download(artist, title, fileTypePreference, downloadDirectory);
                } finally { if (trackSignal.aborted && this.slsk.waitForCancellation) await this.slsk.waitForCancellation(trackSignal); }
                throwIfCancelled(trackSignal);
                if (completed.status === 'needs review') {
                  const saved = this.matchMemory.addReview({ track: { uri, artist, title, displayArtist: row.artist, displayTitle: row.title,
                    artists: track.artists || [], durationMs: track.durationMs || 0, album: track.album || '' },
                    playlistId: job.playlistId, playlistName: job.playlistName, preference: fileTypePreference, directory: downloadDirectory },
                    completed.candidates, followup?.pendingApprovalId);
                  completed.reviewId = saved.id;
                } else {
                  this.downloadHistory.record(uri, fileTypePreference, completed.path, { source: completed.source, match: completed.match });
                  if (followup && followup.approvedSource && completed.source && sourceKey(completed.source) === sourceKey(followup.approvedSource)) this.matchMemory.remember(uri, completed.source, true);
                }
              }
              if (followup?.pendingApprovalId && completed.status !== 'needs review')
                this.matchMemory.removeReview(followup.pendingApprovalId);
              return completed;
            });
            const result = await abortable(work, trackSignal);
            if (result.status !== 'needs review') {
              successCounter++;
              if (result.path) { const stat = fs.statSync(result.path); result.fileRevision = `${stat.size}:${stat.mtimeMs}`; }
            }
            this.status.finishTrack(job, result, null, row);
            labelDownloadResult("", result.status);
          } catch (err) {
            if (signal.aborted) return;
            if (trackSignal.aborted) {
              if (this.slsk.waitForCancellation) await this.slsk.waitForCancellation(trackSignal);
              this.status.finishTrack(job, { status: "skipped by choice" }, null, row);
              return;
            }
            this.failedDownloads.push(uri);
            this.status.finishTrack(job, null, err, row);
            labelDownloadResult(err.message || err);
          } finally {
            signal.removeEventListener("abort", cancelTransfer);
            controller.active.delete(row.id);
          }
        };
      const processTracks = async (items, batchRunner, rowIndexes = items.map((_, index) => index)) => {
        const passId = crypto.randomUUID().replaceAll('-', '');
        if (this.nativeSearchDecisions) this.nativeBatchPasses.set(passId, batchRunner);
        try {
          const action = processTrack(batchRunner);
          await batchRunner.run((track, index) => action(track, index, rowIndexes[index]),
            { waitForNativePlan: this.nativeSearchDecisions });
        } finally { this.nativeBatchPasses.delete(passId); }
      };
      try {
        await processTracks(req.body.tracks, runner);
        if (!signal.aborted) {
          const retryRows = this.nativeSearchDecisions ? await this.selectNativeRetries(job, signal)
            : job.tracks.filter(row => row.done && row.retryable === true && (row.retryPass || 0) < 1);
          if (!signal.aborted && retryRows.length) {
            this.status.log('info', `${job.playlistName}: retrying ${retryRows.length} peer/transfer failures after the first pass.`, job.id);
            for (const row of retryRows) {
              row.done = false; row.state = 'queued'; row.percent = null; row.message = 'Queued for an automatic retry pass.'; row.retryPass = (row.retryPass || 0) + 1;
              row.errorCode = ''; row.retryable = false; job.processed = Math.max(0, job.processed - 1); job.failed = Math.max(0, job.failed - 1);
            }
            const retryTracks = retryRows.map(row => req.body.tracks[Number(row.id)]);
            const retryRunner = new BatchRunner(retryTracks, parallelDownloads, { signal, getLimit: adaptiveLimit, onLimitChange: limit => { job.parallelDownloads = limit; }, onTail: runner.onTail });
            await processTracks(retryTracks, retryRunner, retryRows.map(row => Number(row.id)));
          }
        }
      } finally {
        try {
          this.jobControls.delete(job.id);
          if (signal.aborted) {
            this.status.cancelJob(job);
            process.stdout.write(chalk.yellow(`Cancelled ${job.playlistName}: ${job.processed} of ${job.total} processed.\n`));
          } else {
            this.status.completeJob(job);
            process.stdout.write(chalk.green(`Complete! ${successCounter} of ${req.body.tracks.length} ready; ${job.needsReview} awaiting review.\n`));
          }
        } finally { if (controller.finish) controller.finish(); }
      }
    };
    app.post('/download', localOnly, (req, res) => handleDownload(req, res));

    const runFollowup = async (req, res, context, approvedSource) => {
      const key = `${context.track.uri}|${context.preference}|${context.directory}`;
      if (this.matchActions.has(key)) return res.status(409).json({ error: 'This song is already being checked. Please wait.' });
      if (this.skippedSongs.has(context.track.uri)) return res.status(409).json({ error: 'Unskip this song before downloading it.' });
      this.matchActions.add(key);
      try {
        const pendingApprovalId = this.nativeSearchDecisions && approvedSource ? context.reviewId : undefined;
        if (context.reviewId && !pendingApprovalId) this.matchMemory.removeReview(context.reviewId);
        await handleDownload({ body: { tracks: [context.track], playlistId: context.playlistId, playlistName: context.playlistName,
          fileTypePreference: context.preference, existingAction: 'download', parallelDownloads: 1 } }, res,
          { directory: context.directory, approvedSource, pendingApprovalId });
      } finally { this.matchActions.delete(key); }
    };
    app.post('/matches/:id/approve', localOnly, async (req, res) => {
      try {
        const review = this.matchMemory.data.reviews.find(item => item.id === req.params.id);
        if (!review) return res.status(404).json({ error: 'This review has already been handled.' });
        const candidate = review.candidates.find(item => item.id === req.body.candidateId);
        if (!candidate) return res.status(400).json({ error: 'Choose one of the saved suggestions.' });
        return await runFollowup(req, res, { ...review, reviewId: review.id }, candidate.source);
      } catch (error) { if (!res.headersSent) res.status(500).json({ error: error.message }); }
    });
    app.post('/matches/:id/reject', localOnly, async (req, res) => {
      try {
        const review = this.matchMemory.data.reviews.find(item => item.id === req.params.id);
        if (!review) return res.status(404).json({ error: 'This review has already been handled.' });
        if (this.matchActions.has(`${review.track.uri}|${review.preference}|${review.directory}`)) return res.status(409).json({ error: 'This song is already being checked.' });
        for (const candidate of review.candidates) this.matchMemory.remember(review.track.uri, candidate.source, false);
        return await runFollowup(req, res, { ...review, reviewId: review.id });
      } catch (error) { if (!res.headersSent) res.status(500).json({ error: error.message }); }
    });
    app.post('/tracks/wrong-version', localOnly, async (req, res) => {
      try {
        const { track, playlistId, playlistName, fileTypePreference, expectedFileRevision } = req.body;
        if (!validTrack(track) || !['.mp3', '.flac', '.m4a', '.aiff'].includes(fileTypePreference)) return res.status(400).json({ error: 'A valid song and audio format are required.' });
        if (this.skippedSongs.has(track.uri)) return res.status(409).json({ error: 'Unskip this song before trying another version. The existing file has been left in place.' });
        if ([...this.jobControls.values()].some(control => [...control.active.values()].some(item => item.uri === track.uri))) return res.status(409).json({ error: 'Wait for this song to finish or cancel its current transfer first.' });
        const directory = this.downloadDirectoryFor(playlistId, playlistName);
        const key = `${track.uri}|${fileTypePreference}|${directory}`;
        if (this.matchActions.has(key)) return res.status(409).json({ error: 'This song is already being checked.' });
        this.matchActions.add(key);
        let archived;
        try {
          await this.downloadHistory.withTrack(track.uri, fileTypePreference, async () => {
            const found = this.downloadHistory.find(track.uri, fileTypePreference, directory, track.artist, track.title);
            if (!found || !found.here) throw new Error('No completed song was found in this playlist folder. Refresh the song list.');
            const before = fs.statSync(found.path);
            if (expectedFileRevision !== `${before.size}:${before.mtimeMs}`) throw Object.assign(new Error('The local file has changed since this row was loaded. Refresh the song list before flagging it.'), { status: 409 });
            const hash = await digest(found.path), after = fs.statSync(found.path);
            if (this.shuttingDown) throw Object.assign(new Error('The download engine is stopping. The existing version was kept.'), { status: 409 });
            const admissionError = this.nativeWorkError();
            if (admissionError) throw Object.assign(new Error(admissionError), { status: 409 });
            if (before.size !== after.size || before.mtimeMs !== after.mtimeMs) throw new Error('The file changed while it was being checked. It has been left in place.');
            const folder = path.join(directory, 'Rejected versions', `${Date.now()}-${crypto.randomUUID().slice(0, 8)}`);
            fs.mkdirSync(folder, { recursive: true }); archived = path.join(folder, path.basename(found.path));
            fs.copyFileSync(found.path, archived, fs.constants.COPYFILE_EXCL);
            fs.utimesSync(archived, before.atime, before.mtime);
            this.matchMemory.remember(track.uri, found.source, false, hash);
            const records = this.downloadHistory.data.tracks[this.downloadHistory.key(track.uri, fileTypePreference)] || [];
            for (const record of records) {
              if (record.path === found.path || (record.source && found.source && signature(record.source) === signature(found.source))) record.rejected = true;
            }
            // Persist the rejection before removing the original. The archive
            // keeps its exact filename, and no existing destination is replaced.
            const temporary = this.downloadHistory.filename + '.tmp';
            fs.writeFileSync(temporary, JSON.stringify(this.downloadHistory.data, null, 2)); fs.renameSync(temporary, this.downloadHistory.filename);
            fs.unlinkSync(found.path);
          });
        } finally { this.matchActions.delete(key); }
        this.status.log('warn', `${track.displayArtist || track.artist} - ${track.displayTitle || track.title}: marked as the wrong version. Preserved at ${archived}. Searching again.`);
        return await runFollowup(req, res, { track, playlistId, playlistName, directory, preference: fileTypePreference });
      } catch (error) { if (!res.headersSent) res.status(error.status || 500).json({ error: error.message }); }
    });

    app.get("/tracker", (req, res) => {
      res.send(JSON.stringify(this.failedDownloads));
    });

    if (pipeSession) {
      app.use((error, req, res, next) => {
        if (res.headersSent) return next(error);
        const status = error.status === 413 ? 413 : error.status === 400 ? 400 : 500;
        return res.status(status).json({ error: status === 413 ? "Worker request is too large."
          : status === 400 ? "Worker request contains invalid JSON." : "The worker could not handle the request." });
      });
    }

    let listener;
    if (pipeSession) {
      listener = http.createServer(app);
      listener.on('checkContinue', (req, res) => {
        res.writeHead(417, { Connection: 'close' }).end();
      });
      this.closeWorkerPipe = pipeSession.connect(listener);
      console.log('Waiting for the native app’s private connection.');
    } else {
      listener = app.listen(port, "127.0.0.1", () => console.log(`Listening on ${port}...`));
    }
    this.listener = listener;
    listener.once("close", () => {
      if (!this.shuttingDown && this.slsk.close) this.slsk.close().catch(() => {});
    });
    return listener;
  }

  async shutdown() {
    if (this.shutdownPromise) return this.shutdownPromise;
    this.shuttingDown = true;
    clearTimeout(this.nativeLeaseTimer);
    this.queryTickets?.close();
    this.shutdownPromise = (async () => {
      const active = [...this.jobControls.entries()];
      for (const [jobId, controller] of active) {
        const job = this.status.jobs.find(item => item.id === jobId);
        if (job && ["running", "cancelling"].includes(job.state) && this.status.requestCancel) this.status.requestCancel(job);
        controller.abort();
      }

      this.closeWorkerPipe?.();
      const listenerClosed = new Promise(resolve => {
        if (!this.listener || !this.listener.listening) return resolve();
        this.listener.close(resolve);
        if (this.listener.closeAllConnections) this.listener.closeAllConnections();
      });
      const clientClosed = this.slsk.close ? Promise.resolve().then(() => this.slsk.close()) : Promise.resolve();
      const jobsFinished = Promise.all(active.map(([, controller]) => controller.finished).filter(Boolean));
      const results = await Promise.allSettled([listenerClosed, clientClosed, jobsFinished]);
      const failed = results.find(result => result.status === "rejected");
      if (failed) throw failed.reason;
    })();
    return this.shutdownPromise;
  }

  queuedSearches() {
    const queued = this.slsk.getStatus?.()?.searches?.queued;
    return Number.isSafeInteger(queued) && queued > 0 ? queued : 0;
  }

  async selectNativeRetries(job, signal) {
    const failures = job.tracks.filter(row => row.done && row.errorCode && !row.retryPass && !this.skippedSongs.has(row.uri));
    if (!failures.length || signal.aborted) return [];
    const id = crypto.randomUUID().replaceAll('-', '');
    const selection = new NativeRetrySelection(failures, signal);
    this.nativeRetrySelections.set(id, selection);
    try {
      const rows = await selection.result;
      return rows.filter(row => !this.skippedSongs.has(row.uri));
    } finally { this.nativeRetrySelections.delete(id); }
  }

  nativeWorkError() {
    if (!this.nativeSearchDecisions) return null;
    if (this.shuttingDown || Date.now() - this.nativeDecisionPollAt > 5000)
      return 'The native search decision service is not ready.';
    if (this.jobControls.size >= maxNativeBatches)
      return 'Too many batches are active. Wait for one to finish before starting another.';
    return null;
  }

  renewNativeLease() {
    this.nativeDecisionPollAt = Date.now();
    clearTimeout(this.nativeLeaseTimer);
    this.nativeLeaseTimer = setTimeout(() => {
      for (const [jobId, controller] of this.jobControls) {
        if (controller.signal.aborted) continue;
        this.status.log('warn', 'The native scheduler stopped responding. Cancelling this batch.', jobId);
        controller.abort();
      }
    }, 15000).unref();
  }

  // Exchanges authorization code for access token, as outlined here:
  // https://developer.spotify.com/documentation/general/guides/authorization-guide/#authorization-code-flow
  async setAccessToken(authCode) {
    let options = {
      url: "https://accounts.spotify.com/api/token",
      form: {
        code: authCode,
        redirect_uri: REDIRECT_URI,
        grant_type: "authorization_code",
      },
      headers: {
        Authorization:
          "Basic " +
          new Buffer.from(CLIENT_ID + ":" + CLIENT_SECRET).toString("base64"),
      },
      json: true,
    };

    try {
      const response = await got.post(options.url, {
        form: options.form,
        headers: {
          Authorization:
            "Basic " +
            new Buffer.from(CLIENT_ID + ":" + CLIENT_SECRET).toString("base64"),
        },
      });

      let body = JSON.parse(response.body);
      if (!body.access_token) throw new Error("Spotify did not return an access token.");

      this.access_token = body.access_token;
      this.refresh_token = body.refresh_token;
      this.status.addSecret(body.access_token);
      this.status.addSecret(body.refresh_token);
      return body;
    } catch (err) {
      console.log(`Spotify token exchange failed (HTTP ${err.response ? err.response.statusCode : "unavailable"}).`);
      throw err;
    }
  }
}

function generateRandomString(length) {
  let text = "";
  let possible =
    "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

  for (let i = 0; i < length; i++) {
    text += possible.charAt(Math.floor(Math.random() * possible.length));
  }
  return text;
}

function writeDownloadProgress(count, total, artist, title) {
  let msg =
    count > total
      ? "Complete!"
      : `Downloading ${count} of ${total}, '${title}' by ${artist}... `;

  process.stdout.write(msg);
}

function labelDownloadResult(err = "", status = "success") {
  if (!err) {
    process.stdout.write(chalk.green(`${symbols.success} ${status}\n`));
  } else {
    process.stdout.write(chalk.red(`${symbols.error} ${err}\n`));
  }
}

module.exports = Server;
