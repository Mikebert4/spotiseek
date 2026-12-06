using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class NodeBackendLaunchSpecFactoryTests
{
    [TestMethod]
    public void CreatesPrivatePipeLaunchWithOnlyAllowlistedEnvironmentAndNoSecretsInArguments()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-backend-spec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.js"), "// synthetic fixture");
        try
        {
            var secrets = Credentials();
            var pipe = new SpotifyWorkerPipeSession();
            var spec = NodeBackendLaunchSpecFactory.Create(
                Path.Combine(root, "node.exe"), root, secrets,
                new Dictionary<string, string?>
                {
                    ["SystemRoot"] = "C:\\Windows", ["PATH"] = "C:\\Windows\\System32",
                    ["UNRELATED_SECRET"] = "must-not-be-inherited",
                    ["SPOTIFY_CLIENT_ID"] = "ignored-host-client-id", ["SPOTIFY_CLIENT_SECRET"] = "ignored-host-secret",
                    ["SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER"] = Path.Combine(root, "untrusted host value")
                }, pipe, root, defaultDownloadFolder: Path.Combine(root, "Redirected Music"));

            Assert.AreEqual(Path.GetFullPath(root), spec.WorkingDirectory);
            CollectionAssert.AreEqual(new[] { "index.js" }, spec.Arguments.ToArray());
            Assert.AreEqual(new Uri("http://127.0.0.1:8888/status"), spec.ReadinessUri);
            Assert.AreEqual("1", spec.Environment["SPOTIFYSEEK_SUPERVISED"]);
            Assert.AreEqual(pipe.Name, spec.Environment[SpotifyWorkerPipeSession.NameVariable]);
            Assert.AreEqual(Path.GetFullPath(root), spec.Environment["SPOTIFYSEEK_DATA_ROOT"]);
            Assert.AreEqual(Path.Combine(root, "Redirected Music"), spec.Environment["SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER"]);
            var pipeKey = spec.Environment[SpotifyWorkerPipeSession.KeyVariable]!;
            Assert.IsTrue(spec.SensitiveValues.Contains(pipeKey));
            Assert.IsFalse(spec.Arguments.Any(argument => argument.Contains(pipeKey, StringComparison.Ordinal)));
            Assert.IsFalse(spec.Environment.ContainsKey("PORT"), "The supervised worker uses the named pipe.");
            Assert.IsFalse(spec.InheritEnvironment);
            Assert.IsFalse(spec.Environment.ContainsKey("UNRELATED_SECRET"));
            foreach (var (name, value) in secrets)
            {
                var workerNeedsValue = name.StartsWith("SLSK_", StringComparison.Ordinal);
                Assert.IsFalse(spec.Arguments.Any(argument => argument.Contains(value!, StringComparison.Ordinal)));
                Assert.AreEqual(workerNeedsValue, spec.SensitiveValues.Contains(value!));
                Assert.AreEqual(workerNeedsValue, spec.Environment.ContainsKey(name));
                if (workerNeedsValue) Assert.AreEqual(value, spec.Environment[name]);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void RejectsMissingCredentialInsteadOfStartingAnUnauthenticatedWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-backend-spec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.js"), "// synthetic fixture");
        try
        {
            var credentials = Credentials().ToDictionary(pair => pair.Key, pair => pair.Value);
            credentials.Remove("SLSK_PW");
            Assert.ThrowsExactly<ArgumentException>(() => NodeBackendLaunchSpecFactory.Create(
                Path.Combine(root, "node.exe"), root, credentials, new Dictionary<string, string?>(), new SpotifyWorkerPipeSession(), root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Dictionary<string, string?> Credentials() => new()
    {
        ["SPOTIFY_CLIENT_ID"] = "dummy-client-id",
        ["SPOTIFY_CLIENT_SECRET"] = "dummy-client-secret",
        ["SLSK_USER"] = "dummy-user",
        ["SLSK_PW"] = "dummy-password",
    };
}
