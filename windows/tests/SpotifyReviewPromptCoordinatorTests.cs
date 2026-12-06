using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyReviewPromptCoordinatorTests
{
    [TestMethod]
    public void OnlyOneReviewDialogCanBeOpenAtATime()
    {
        var coordinator = new SpotifyReviewPromptCoordinator();

        Assert.IsTrue(coordinator.TryBeginDialog());
        Assert.IsFalse(coordinator.TryBeginDialog());
        coordinator.CompleteDialog();
        Assert.IsTrue(coordinator.TryBeginDialog());
    }

    [TestMethod]
    public void CompletionPromptWaitsUntilTheCurrentReviewDialogClosesAndIsDeliveredOnce()
    {
        var coordinator = new SpotifyReviewPromptCoordinator();
        Assert.IsTrue(coordinator.TryBeginDialog());

        coordinator.DeferPrompt();
        Assert.IsFalse(coordinator.TryTakeDeferredPrompt());

        coordinator.CompleteDialog();
        Assert.IsTrue(coordinator.TryTakeDeferredPrompt());
        Assert.IsFalse(coordinator.TryTakeDeferredPrompt());
    }

    [TestMethod]
    public void CompletionPromptRequestedWithoutAnOpenDialogCanBeProcessedImmediately()
    {
        var coordinator = new SpotifyReviewPromptCoordinator();
        coordinator.DeferPrompt();

        Assert.IsTrue(coordinator.TryTakeDeferredPrompt());
        Assert.IsFalse(coordinator.TryTakeDeferredPrompt());
    }
}
