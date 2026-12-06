# Legacy worker source snapshot

This folder freezes the current Node worker implementation for the native migration bridge. It contains JavaScript runtime and regression-test source plus the exact npm manifest and lockfile. It excludes the legacy React client, public web assets, `node_modules`, logs, local settings, credentials and downloaded audio.

The snapshot keeps the existing supervised Node process available while native UI and workflow logic are ported. It is a transition artifact, not the target architecture. Port the search, matching, playlist and transfer behavior into the native app with parity tests, then retire this worker in the agreed stages.

The runtime entry point is `runtime/index.js`; install exact dependencies with `npm ci` in `runtime` and run its test suite with `npm test`. Build and installer tooling must use this folder only; never copy the top-level legacy `server` directory wholesale.
