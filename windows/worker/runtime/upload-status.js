// This slsk-client version downloads files but has no file uploader. Keep the
// empty share configuration explicit and report its capability separately from
// search/control peers and the downloads requested by SpotifySeek itself.
const sharedFolders = Object.freeze([]);

function getUploadStatus() {
  return {
    supported: false,
    activeConnections: 0,
    allowedConnections: 0,
    sharedFolders: sharedFolders.length,
  };
}

module.exports = { sharedFolders, getUploadStatus };
