# SpotifySeek native Windows migration

## Agreed product rules

- The user interface is a native WinUI 3 application written in C# with Windows App SDK controls. Do not embed a webpage or use Electron, Tauri, or WebView for the product UI.
- Windows x64 is the only initial target.
- The existing Node downloader remains a supervised child process during the first migration. A later backend merge is a separate stage.
- Spotify approval opens the user's normal browser and returns to SpotifySeek through Authorization Code with PKCE.
- Closing the main window with the red X cancels work, cleans partial transfers, stops the Node worker and exits. There is no tray process, hidden service, or auto-restart.
- Existing music, history, skips, match feedback, reviews, credentials and download-location choices remain in place and configurable. The native application may start with clean code, but must not silently reset user state.
- Ship a conventional x64 installer with Start Menu entry, optional desktop shortcut, Add/Remove Programs uninstall, and no removal of user music or settings. Keep the publish layout suitable for a future portable distribution.
- Do not rename, move, overwrite, or delete completed music files during migration.

## Staged plan and acceptance gates

Each stage starts with a short challenge review: expected benefit, strongest counterargument, data/process risks and a test that could disprove the approach. Record the outcome below before moving to the next stage.

| Stage | Work | Required evidence before advancing |
|---|---|---|
| 1. Freeze current behaviour and data | Preserve the current Node implementation and document its persistence contracts. | Existing backend suite passes; data filenames, versions and locations are recorded; no live job is interrupted. |
| 2. Native shell and installer skeleton | Create the x64 WinUI 3 app shell and installer project. Keep the interface native and keep user data outside the install directory. | Windows x64 build succeeds; native UI smoke test passes; install/uninstall test preserves user data and music. **Complete:** x64 Release publish and production setup compile passed; native shell smoke passed on Debug, Release and published app; 14 core tests and 18 installer contract assertions passed; unique-identity installer integration smoke passed install, shortcut, upgrade, ARP removal and state/music preservation. |
| 3. Process supervision | Make the native app the sole owner of the Node worker lifecycle and logs. | Automated tests cover startup, readiness, unexpected exit, cancellation, graceful stop and no orphan process after window close. |
| 4. Existing worker integration | Start the existing Node server behind the app; migrate Spotify login to PKCE and pass credentials safely. | Integration tests cover OAuth callback/state, worker health, restart and data path; no credential appears in logs or command lines. |
| 5. Download workflow | Port playlist selection, latest refresh, preview, start/cancel, song table and progress. | UI-to-worker contract tests cover a fake playlist and transfer; live acceptance confirms current Spotify data and correct destinations. |
| 6. User libraries and settings | Port reviews, skips, search feedback, folder selection, parallelism and activity/log views. | Persistence and UI tests prove round trips without changing existing files or settings. |
| 7. Private IPC | Replace loopback HTTP with a Windows named-pipe protocol. | Protocol tests cover framing, malformed input, cancellation, backpressure, authorization and worker disconnect. |
| 8. Remove old UI launch path | Stop using React and the visible PowerShell launcher after parity is demonstrated. | End-to-end test proves the native window owns all services and red-X shutdown leaves none; source scan confirms no WebView-based UI. |
| 9. Release hardening | Build the x64 installer and test upgrades, uninstall, crash recovery and long batches. | Installer tests verify shortcuts, ARP entry, clean removal, preserved AppData/music and x64-only output. |
| 10. Optional backend merge | Consider porting Node logic into C# only after native parity. | Separate design review and behavioural parity suite; do not combine with the UI migration. |

## Stage 1 baseline (2026-12-06)

- Existing backend regression suite: 120 passed, 0 failed.
- WinUI 3 project scaffold generated with the Microsoft WinApp CLI 0.8.0 and built for `win-x64`: 0 warnings, 0 errors.
- The prior SpotifySeek backend was not reachable during the snapshot; no live job was interrupted.
- Existing persisted state is under `%LOCALAPPDATA%\SpotifySeek`. Current files include `download-history.json`, `download-settings.json`, `skipped-songs.json`, `track-matches.json`, `search-policy.json`, and encrypted PowerShell `settings.xml`.
- The JSON state files use version 1. The download folder and parallel limit are in `download-settings.json`; credentials are in the encrypted `settings.xml`. Do not copy credential values into test fixtures, logs or repository files.
- Original state files and music files have not been modified by this migration work.

## Current stage

Stages 1, 2 and 3 are complete; Stages 4 and 5 are in progress. The WinUI project is isolated at `windows/native`. A clean Node worker source snapshot now lives at `windows/worker/runtime`; it excludes the legacy webpage and all user downloads. The app still does not launch it yet. Native matching and query-planning logic is being ported with parity tests before connecting the workflow.

## Challenge review for Stage 2

- **Case for:** WinUI 3 gives SpotifySeek the native Windows control and accessibility model agreed for the product, while a separate core library keeps business and migration logic testable without launching a window.
- **Counterargument:** WinUI 3 packaging and runtime deployment add moving parts compared with WPF; a packaged template can also complicate a conventional installer and future portable build.
- **Decision:** Keep the UI on WinUI 3 and use a framework-dependent unpackaged x64 app with a conventional per-user Inno Setup installer. Keep app-specific WinUI binaries with the app; download the .NET Desktop Runtime, Windows App SDK runtime and VC++ redistributable from Microsoft during setup only when missing, verify pinned SHA-256 hashes, and leave shared runtimes installed after SpotifySeek is removed. A separate portable profile remains a later option.
- **Stage 2 evidence:** The native x64 Release build passed with 0 warnings/errors; native core tests passed 35/35; the WinUI app smoke passed on the optimized framework-dependent publish; installer contract checks passed; the test-identity installer smoke passed install, Start Menu/optional desktop links, in-place upgrade, Add/Remove Programs cleanup, and preservation of synthetic state/music files. After excluding unused Windows ML/AI packages and moving shared .NET/Windows App SDK/VC++ runtimes to install-time downloads, the setup executable measured 17,554,154 bytes (16.74 MiB), down from 202,646,069 bytes (193.26 MiB), a 91.3% reduction. The app publish is 52,864,526 bytes (50.42 MiB) with ReadyToRun enabled. The installer test ran on a machine where all three shared runtimes were already installed, so its skip-existing path was exercised; a clean-machine download, hash rejection and UAC flow remains unverified and is a Stage 9 acceptance item.
- **Installer tooling note:** The standard Inno Setup compiler installer hit Windows access denied while creating its per-user Start Menu/registry entries. Installing the compiler in portable mode succeeded. This did not come from SpotifySeek setup; SpotifySeek's own installer is configured for per-user installation without mandatory elevation.
- **Unresolved release consideration:** Inno Setup 7 showed a non-commercial-use notice. Confirm the applicable licence before any commercial release.

## Challenge review for Stage 3

- **Case for:** A single supervisor in the WinUI app can own worker startup, readiness, log streaming, cancellation and shutdown, making the red-X lifecycle testable and preventing stray Node processes.
- **Counterargument:** Process-tree termination can be unreliable if the worker spawns descendants, while aggressive kill-on-close could truncate active downloads or corrupt partial-transfer handling.
- **Risks to control:** Determine the existing cancellation/partial-file cleanup contract first; launch the worker without exposing secrets in arguments; use an OS process Job Object (or equivalent ownership boundary) and a graceful-stop timeout before forced termination; do not add background restart behaviour.
- **Disconfirming tests:** Fake worker integration tests should exercise startup failure, readiness timeout, unexpected exit, graceful stop, cancellation, stubborn descendants and app/window close, asserting that no owned process survives and completed files are untouched.
- **Decision:** Use an injectable worker contract, loopback readiness probe and Windows Job Object with kill-on-close. Try the backend's stdin `shutdown` command first, then terminate the owned process tree after a bounded timeout. Do not restart automatically.
- **Stage 3 evidence:** The Windows x64 test suite passed 30 tests with 0 failures and 0 skips, including real process-job tests for descendant cleanup, forced shutdown and stdout/stderr draining. Release build passed with 0 warnings and 0 errors; native window smoke passed. The shell owns the supervisor and the red-X path awaits its stop operation. Stage 4 will start the real Node backend through this contract.

## Challenge review for Stage 4

- **Case for:** Running the existing Node server as a child preserves proven download behaviour while the native UI is built in stages.
- **Counterargument:** The legacy server assumes environment-based credentials and loopback HTTP, which can expose secrets or create port conflicts if the native boundary is careless.
- **Risks to control:** Preserve the existing `%LOCALAPPDATA%\\SpotifySeek` data files; read the DPAPI-encrypted settings without logging credential values; keep secrets out of command-line arguments and inherited unrelated environment; redact worker output; never connect real Spotify or Soulseek during tests.
- **Decision:** Build a fixed-port (`127.0.0.1:8888`) launch specification for `node.exe server\\index.js`, with an explicit Windows environment allowlist, `SPOTIFYSEEK_SUPERVISED=1`, startup readiness and secret redaction. Load the existing encrypted credentials only after the dummy-value launch contract is tested.
- **Progress evidence:** The launch-spec builder validates the backend entry point and four required credential names, passes credentials only through the child environment, and excludes arbitrary parent environment values. The PowerShell credential reader imports the legacy encrypted file in an isolated helper process and never logs its output; a Windows test creates and reads a temporary DPAPI-encrypted fixture with dummy values. The startup coordinator connects the reader, allowlisted launch spec and supervisor; tests prove the worker is not started when credential reading fails. A minimal worker snapshot and lockfile are versioned under `windows/worker/runtime`; its 124 regression tests pass from a fresh `npm ci --ignore-scripts`. The native app is not yet wired to launch this worker, Node itself is not yet staged into the installer, and Spotify OAuth PKCE remains incomplete.
- **Current Stage 4 verification (2026-12-06):** Native core tests passed 49/49; worker snapshot tests passed 124/124; the native x64 Release build had 0 warnings and errors. No real credentials, backend process, Spotify connection, Soulseek connection or music files were used.

## Installer size audit (2026-12-06)

- The previous production setup measured 202,646,069 bytes (193.26 MiB). Its published app directory measured 219,741,232 bytes (209.56 MiB). The installer also carried a 125,486,904-byte Windows App Runtime installer and an 18,863,624-byte VC++ redistributable as compressed temporary setup payloads.
- The previous aggregate `Microsoft.WindowsAppSDK` package added Windows AI/ML runtime assets not used by SpotifySeek, including `onnxruntime.dll` (22.49 MiB) and `DirectML.dll` (17.83 MiB). Replacing it with the WinUI and shared Runtime components removed these unneeded app-local assets; the framework-dependent publish also avoids copying the .NET runtime into every app installation.
- The updated setup measures 17,554,154 bytes (16.74 MiB). Its app payload is 52,864,526 bytes (50.42 MiB) with ReadyToRun enabled. Missing .NET Desktop 11.0, Windows App SDK 2.7 and VC++ runtime packages are fetched from their vendor URLs during setup and checked against SHA-256 values calculated from publisher-signed build inputs. Already installed packages are skipped. This reduces the setup download; users who lack all prerequisites still download those packages during installation.
- Keep in the installer: native app files, WinUI projections/controls, application resources and launch code. Keep in shared system locations: vendor runtimes, which must remain after SpotifySeek uninstall. Keep out of the installer and repository: saved settings/credentials, user state, logs, music and any future per-user data.
- The existing Node runtime and server dependencies are not yet part of the native installer; Stage 4 must define their private runtime layout before backend startup can be enabled. The actual first-time missing-prerequisite download, corrupt-hash rejection, UAC path and clean-machine install still need an isolated acceptance test.

## Challenge review for Stage 5

- **Case for:** Porting the confidence scorer and query planner into the native core makes the application's key “search, review or download” decision independently testable and removes dependence on a browser UI for those rules.
- **Counterargument:** Maintaining two implementations temporarily can create subtle threshold or Unicode differences that cause an incorrect automatic download. Porting should therefore follow measured parity, not a line-by-line rewrite assumption.
- **Risks to control:** Preserve persisted source keys/signatures, exact-Unicode-first searches, title-version distinctions, duration limits, review bands and the 90% automatic threshold. Keep test inputs synthetic and do not connect to Soulseek or write music files.
- **Disconfirming tests:** Compare native score/eligibility/alias outcomes against fixtures generated by the current Node implementation; include wrong artists, remixes, title numbers, duration outliers, diacritics, Latin aliases, saved rejection feedback, sort order and review thresholds.
- **Decision:** Port the deterministic matcher and query planner first, then the cancellable search orchestration and playlist/download UI in small vertical slices. Keep the versioned Node worker as the temporary behavioral reference until parity gates pass; do not claim end-to-end native download until UI-to-worker and file-preservation tests pass.
- **Progress evidence:** `SpotifyTrackMatcher` and `SpotifyTrackQueryPlanner` now have native tests using expected outcomes captured from the current Node source, including exact-first `LUCØ` queries, a complete seven-query Unicode/album fallback plan, high-confidence exact matches, reviewable fuzzy matches, version/duration rejection, feedback signatures and format ranking. Reviewer-found duration edge behaviour is covered; positive infinity is rejected, while absent, zero, negative, negative infinity and NaN durations remain unavailable just as in Node. `AutoDownloadEligible` makes the 90% automatic-transfer boundary explicit alongside the 75% reviewable boundary. The native suite passes 49 tests and the snapshot passes 124; playlist UI and real transfer orchestration remain future work. The Node worker remains authoritative until the broader search orchestration is ported and differentially verified.
