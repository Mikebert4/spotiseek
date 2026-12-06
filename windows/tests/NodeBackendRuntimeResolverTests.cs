using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class NodeBackendRuntimeResolverTests
{
    [TestMethod]
    public void PrefersTheAppPrivateRuntimeOverNodeOnPath()
    {
        using var fixture = new RuntimeFixture();
        var privateNode = fixture.AddPrivateNode();
        var pathNode = fixture.AddPathNode();

        var runtime = NodeBackendRuntimeResolver.Resolve(fixture.AppDirectory, fixture.SearchPathDirectory);

        Assert.AreEqual(privateNode, runtime.NodeExecutable);
        Assert.AreEqual(fixture.WorkerDirectory, runtime.WorkerDirectory);
        Assert.AreNotEqual(pathNode, runtime.NodeExecutable);
    }

    [TestMethod]
    public void UsesPathNodeForDevelopmentWhenPrivateRuntimeIsAbsent()
    {
        using var fixture = new RuntimeFixture();
        var pathNode = fixture.AddPathNode();

        var runtime = NodeBackendRuntimeResolver.Resolve(fixture.AppDirectory, fixture.SearchPathDirectory, allowPathFallback: true);

        Assert.AreEqual(pathNode, runtime.NodeExecutable);
    }

    [TestMethod]
    public void MissingWorkerOrLockedDependenciesFailBeforeAProcessCanStart()
    {
        using var fixture = new RuntimeFixture(createDependencies: false);
        fixture.AddPathNode();

        var error = Assert.ThrowsExactly<FileNotFoundException>(() =>
            NodeBackendRuntimeResolver.Resolve(fixture.AppDirectory, fixture.SearchPathDirectory, allowPathFallback: true));

        StringAssert.Contains(error.Message, "dependencies are incomplete");
    }

    [TestMethod]
    public void MissingNodeRuntimeDoesNotInventAnExecutablePath()
    {
        using var fixture = new RuntimeFixture();

        var error = Assert.ThrowsExactly<FileNotFoundException>(() =>
            NodeBackendRuntimeResolver.Resolve(fixture.AppDirectory, fixture.SearchPathDirectory));

        StringAssert.Contains(error.Message, "could not find its private Node runtime");
    }

    [TestMethod]
    public void ProductionResolutionIgnoresNodeFoundOnlyOnPath()
    {
        using var fixture = new RuntimeFixture();
        fixture.AddPathNode();

        var error = Assert.ThrowsExactly<FileNotFoundException>(() =>
            NodeBackendRuntimeResolver.Resolve(fixture.AppDirectory, fixture.SearchPathDirectory));

        StringAssert.Contains(error.Message, "could not find its private Node runtime");
    }

    private sealed class RuntimeFixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"SpotifySeekRuntimeTests-{Guid.NewGuid():N}");
        public string AppDirectory { get; }
        public string WorkerDirectory { get; }
        public string SearchPathDirectory { get; }

        public RuntimeFixture(bool createDependencies = true)
        {
            AppDirectory = Path.Combine(root, "app");
            WorkerDirectory = Path.Combine(AppDirectory, "worker", "runtime");
            SearchPathDirectory = Path.Combine(root, "path");
            Directory.CreateDirectory(WorkerDirectory);
            Directory.CreateDirectory(SearchPathDirectory);
            File.WriteAllText(Path.Combine(WorkerDirectory, "index.js"), "// synthetic worker entry");
            File.WriteAllText(Path.Combine(WorkerDirectory, "package-lock.json"), "{}");
            if (createDependencies)
            {
                foreach (var package in new[] { "express", "slsk-client" })
                {
                    var directory = Path.Combine(WorkerDirectory, "node_modules", package);
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(Path.Combine(directory, "package.json"), "{}");
                }
            }
        }

        public string AddPrivateNode()
        {
            var path = Path.Combine(AppDirectory, "runtime", "node", "node.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "synthetic executable marker");
            return path;
        }

        public string AddPathNode()
        {
            var path = Path.Combine(SearchPathDirectory, "node.exe");
            File.WriteAllText(path, "synthetic executable marker");
            return path;
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
