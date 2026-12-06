const fs = require('node:fs');
const path = require('node:path');
const { stateFile } = require('./state-paths');
const crypto = require('node:crypto');
const { execFile } = require('node:child_process');
const { musicDirectory } = require('./download-paths');

const isAbsoluteFolder = value => typeof value === 'string' && path.isAbsolute(value) && !/[\x00-\x1f]/.test(value);

class DownloadSettings {
  constructor(filename = stateFile('download-settings.json'), nativeDefaultFolder) {
    this.filename = filename;
    this.data = { version: 1, revision: 0, parentFolder: musicDirectory, parallelDownloads: 10 };
    if (fs.existsSync(filename)) {
      const data = JSON.parse(fs.readFileSync(filename, 'utf8'));
      if (data.version !== 1 || typeof data.parentFolder !== 'string' || !path.isAbsolute(data.parentFolder)) throw new Error('The download location settings are unreadable. Keep the settings file for recovery.');
      if (data.parallelDownloads !== undefined && (!Number.isInteger(data.parallelDownloads) || data.parallelDownloads < 1 || data.parallelDownloads > 20)) throw new Error('The saved parallel download limit is invalid.');
      this.data = { ...this.data, ...data };
    } else if (nativeDefaultFolder !== undefined) {
      const directory = path.dirname(filename);
      const hasLegacyState = ['download-history.json', 'settings.xml']
        .some(name => fs.existsSync(path.join(directory, name)));
      if (!hasLegacyState) {
        if (!isAbsoluteFolder(nativeDefaultFolder)) throw new Error('The default download folder must be an absolute path.');
        // Save the initial choice before a first batch can write history.
        this.#save({ ...this.data, parentFolder: path.resolve(nativeDefaultFolder) });
      }
    }
  }
  snapshot() { return { ...this.data }; }
  set(parentFolder) {
    return this.update({ parentFolder });
  }
  update(values) {
    const parentFolder = values.parentFolder === undefined ? this.data.parentFolder : values.parentFolder;
    const parallelDownloads = values.parallelDownloads === undefined ? this.data.parallelDownloads : values.parallelDownloads;
    if (!Number.isInteger(parallelDownloads) || parallelDownloads < 1 || parallelDownloads > 20) throw new Error('Choose a whole number from 1 to 20 simultaneous songs.');
    if (!isAbsoluteFolder(parentFolder)) throw new Error('Choose an existing folder using its full path.');
    const resolved = path.resolve(parentFolder);
    if (values.parentFolder !== undefined && resolved !== this.data.parentFolder) {
      let stat;
      try { stat = fs.statSync(resolved); } catch (_) { throw new Error('This folder cannot be reached. Choose an existing folder.'); }
      if (!stat.isDirectory()) throw new Error('Choose a folder, rather than a file.');
    }
    return this.#save({ version: 1, revision: Math.max(Date.now(), this.data.revision + 1), parentFolder: resolved, parallelDownloads });
  }
  #save(data) {
    fs.mkdirSync(path.dirname(this.filename), { recursive: true });
    const temporary = `${this.filename}.${crypto.randomUUID()}.tmp`;
    try { fs.writeFileSync(temporary, JSON.stringify(data, null, 2)); fs.renameSync(temporary, this.filename); this.data = data; }
    finally { try { fs.unlinkSync(temporary); } catch (_) {} }
    return this.snapshot();
  }
}

function chooseFolder(parentFolder) {
  if (process.platform !== 'win32') return Promise.reject(new Error('Enter the folder path and choose Save location.'));
  const script = `Add-Type -AssemblyName System.Windows.Forms
$owner = New-Object System.Windows.Forms.Form
$owner.TopMost = $true
$dialog = New-Object System.Windows.Forms.FolderBrowserDialog
$dialog.Description = 'Choose the parent folder for SpotifySeek playlists'
$dialog.SelectedPath = $env:SPOTIFYSEEK_BROWSE_ROOT
try { if ($dialog.ShowDialog($owner) -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::OutputEncoding = [Text.Encoding]::UTF8; [Console]::Write($dialog.SelectedPath) } }
finally { $dialog.Dispose(); $owner.Dispose() }`;
  return new Promise((resolve, reject) => {
    const executable = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
    execFile(executable, ['-NoProfile', '-STA', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64')], {
      windowsHide: true, timeout: 120000, encoding: 'utf8', env: { ...process.env, SPOTIFYSEEK_BROWSE_ROOT: parentFolder },
    }, (error, stdout) => error ? reject(new Error('The folder picker could not complete. Enter a folder path and choose Save location.')) : resolve(stdout.replace(/^\uFEFF/, '').trim() || null));
  });
}
module.exports = { DownloadSettings, chooseFolder };
