const os = require("os");
const path = require("path");

const musicDirectory = path.join(os.homedir(), "OneDrive", "Music");
const likedSongsDirectory = path.join(musicDirectory, "Spotify Liked");

function safePathPart(value, maxLength = 120) {
  let name = String(value || "")
    .replace(/[<>:"/\\|?*\x00-\x1f]/g, "_")
    .replace(/\s+/g, " ")
    .trim()
    .slice(0, maxLength)
    .replace(/[. ]+$/g, "");
  if (!name || name === "." || name === "..") name = "Untitled";
  if (/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)/i.test(name)) name = "_" + name;
  return name.slice(0, maxLength).replace(/[. ]+$/g, "");
}

function getDownloadDirectory(playlistId, playlistName, parentFolder = musicDirectory) {
  // Older clients did not send playlist metadata and used the Liked Songs folder.
  if (!playlistId || playlistId === "__liked_songs__") return path.join(parentFolder, "Spotify Liked");
  if (typeof playlistId !== "string" || !/^[a-zA-Z0-9_-]{1,64}$/.test(playlistId)) {
    const error = new Error("Invalid playlist identifier.");
    error.code = "INVALID_PLAYLIST";
    throw error;
  }
  const suffix = ` [${playlistId}]`;
  const folderName = safePathPart(playlistName || "Playlist", 80 - suffix.length) + suffix;
  return path.join(parentFolder, folderName);
}

module.exports = { getDownloadDirectory, likedSongsDirectory, musicDirectory, safePathPart };
