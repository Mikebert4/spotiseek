using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class DataPathTests
{
    [TestMethod]
    public void DefaultDirectoryUsesLocalAppDataAndLegacyFilenames()
    {
        var paths = SpotifySeekDataPaths.FromArguments(@"C:\Users\Fixture\AppData\Local");

        Assert.AreEqual(@"C:\Users\Fixture\AppData\Local\SpotifySeek", paths.Root);
        Assert.AreEqual("download-history.json", Path.GetFileName(paths.DownloadHistory));
        Assert.AreEqual("download-settings.json", Path.GetFileName(paths.DownloadSettings));
        Assert.AreEqual("skipped-songs.json", Path.GetFileName(paths.SkippedSongs));
        Assert.AreEqual("track-matches.json", Path.GetFileName(paths.TrackMatches));
        Assert.AreEqual("search-policy.json", Path.GetFileName(paths.SearchPolicy));
        Assert.AreEqual("settings.xml", Path.GetFileName(paths.EncryptedCredentials));
        Assert.AreEqual("native-preferences.json", Path.GetFileName(paths.NativePreferences));
    }

    [TestMethod]
    public void ExplicitDataDirectorySupportsPortableAndLegacyLauncherArgumentForms()
    {
        var equalsForm = SpotifySeekDataPaths.FromArguments(@"C:\Users\Fixture\AppData\Local", [@"--data-directory=D:\SpotifySeekPortable\data"]);
        var separateForm = SpotifySeekDataPaths.FromArguments(@"C:\Users\Fixture\AppData\Local", ["--data-directory", @"D:\SpotifySeekPortable\data"]);

        Assert.AreEqual(@"D:\SpotifySeekPortable\data", equalsForm.Root);
        Assert.AreEqual(equalsForm.Root, separateForm.Root);
    }

    [TestMethod]
    public void RelativeOrMissingDataDirectoryIsRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SpotifySeekDataPaths.FromArguments("relative"));
        Assert.ThrowsExactly<ArgumentException>(() => SpotifySeekDataPaths.FromArguments(@"C:\Local", ["--data-directory"]));
        Assert.ThrowsExactly<ArgumentException>(() => SpotifySeekDataPaths.FromArguments(@"C:\Local", ["--data-directory=relative"]));
    }

    [TestMethod]
    public void DuplicateDataDirectoryOverrideIsRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SpotifySeekDataPaths.FromArguments(@"C:\Local", ["--data-directory", @"C:\One", "--data-directory", @"C:\Two"]));
    }

    [TestMethod]
    public void ADataFolderLeaseBlocksASecondOwnerAndCanBeReopenedAfterClose()
    {
        var root = Directory.CreateTempSubdirectory("spotifyseek-lease-");
        try
        {
            var paths = SpotifySeekDataPaths.FromArguments(root.FullName, ["--data-directory", root.FullName]);
            using (paths.AcquireWorkerLease())
            {
                var error = Assert.ThrowsExactly<IOException>(() => paths.AcquireWorkerLease());
                StringAssert.Contains(error.Message, "Another SpotifySeek window");
            }
            using var reopened = paths.AcquireWorkerLease();
            Assert.IsTrue(reopened.CanWrite);
        }
        finally
        {
            File.Delete(Path.Combine(root.FullName, "native-worker.lock"));
            root.Delete();
        }
    }
}
