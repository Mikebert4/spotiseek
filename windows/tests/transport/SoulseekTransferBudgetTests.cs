using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekTransferBudgetTests
{
    [TestMethod]
    public void FirstByteDeadlineExpiresAtNinetySecondsAndLateProgressCannotReviveIt()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        clock.Advance(89_999);
        Assert.IsNull(budget.Status.Timeout);
        Assert.IsFalse(budget.GrantFinalGrace());
        Assert.AreEqual(TimeSpan.FromMilliseconds(1), budget.Status.Remaining);
        clock.Advance(1);

        var failure = Assert.ThrowsExactly<SoulseekTransferTimeoutException>(() => budget.RecordProgress(1));
        Assert.AreEqual(SoulseekTransferTimeout.NoProgress, failure.Reason);
        Assert.AreEqual(0L, budget.Status.ReceivedBytes);
    }

    [TestMethod]
    public void DuplicateByteCountsDoNotExtendTheIdleDeadline()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        clock.Advance(80_000);
        budget.RecordProgress(16);
        clock.Advance(29_999);
        budget.RecordProgress(16);
        Assert.IsTrue(budget.Status.Extended);
        Assert.IsNull(budget.Status.Timeout);
        clock.Advance(1);

        Assert.AreEqual(SoulseekTransferTimeout.Stalled, budget.Status.Timeout);
        Assert.IsFalse(budget.GrantFinalGrace());
    }

    [TestMethod]
    public void ContinuousProgressReachesTheFourMinuteLimitUnlessGraceWasGrantedBeforeIt()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        for (var index = 1; index <= 9; index++)
        {
            clock.Advance(25_000);
            budget.RecordProgress(index);
        }
        clock.Advance(14_999);
        Assert.IsNull(budget.Status.Timeout);
        Assert.IsTrue(budget.Status.Extended);
        clock.Advance(1);
        Assert.AreEqual(SoulseekTransferTimeout.MaximumDuration, budget.Status.Timeout);
        Assert.IsFalse(budget.GrantFinalGrace());
    }

    [TestMethod]
    public void FinalGraceCanCrossFourMinutesButCannotBeRenewedOrExtendPastFourMinutesThirty()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        for (var index = 1; index <= 9; index++)
        {
            clock.Advance(25_000);
            budget.RecordProgress(index);
        }
        clock.Advance(14_999);
        budget.RecordProgress(10);
        Assert.IsTrue(budget.GrantFinalGrace());
        clock.Advance(1);
        Assert.IsTrue(budget.Status.Finishing);
        Assert.IsNull(budget.Status.Timeout);
        Assert.IsFalse(budget.GrantFinalGrace());
        clock.Advance(29_998);
        budget.RecordProgress(11);
        Assert.IsNull(budget.Status.Timeout);
        clock.Advance(1);
        Assert.AreEqual(SoulseekTransferTimeout.FinalWindow, budget.Status.Timeout);
        clock.Advance(1);
        Assert.AreEqual(TimeSpan.FromSeconds(270), budget.Status.ActiveTime);
        Assert.AreEqual(SoulseekTransferTimeout.FinalWindow, budget.Status.Timeout);
    }

    [TestMethod]
    public void RetryPreservesActiveTimeButRestartsTheFirstByteClockAfterSearching()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        budget.RecordProgress(16);
        clock.Advance(30_000);
        Assert.AreEqual(SoulseekTransferTimeout.Stalled, budget.Status.Timeout);
        budget.EndAttempt();
        clock.Advance(3_600_000);
        Assert.AreEqual(TimeSpan.FromSeconds(30), budget.Status.ActiveTime);
        Assert.IsFalse(budget.Status.Extended);

        budget.BeginAttempt();
        Assert.AreEqual(0L, budget.Status.ReceivedBytes);
        clock.Advance(89_999);
        Assert.IsNull(budget.Status.Timeout);
        Assert.AreEqual(TimeSpan.FromMilliseconds(119_999), budget.Status.ActiveTime);
        clock.Advance(1);
        Assert.AreEqual(SoulseekTransferTimeout.NoProgress, budget.Status.Timeout);
    }

    [TestMethod]
    public void GraceStillExpiresWhileLookingForADifferentPeer()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        clock.Advance(85_000);
        budget.RecordProgress(8);
        clock.Advance(5_000);
        Assert.IsTrue(budget.GrantFinalGrace());
        budget.EndAttempt();
        clock.Advance(30_000);

        var failure = Assert.ThrowsExactly<SoulseekTransferTimeoutException>(budget.BeginAttempt);
        Assert.AreEqual(SoulseekTransferTimeout.FinalWindow, failure.Reason);
        Assert.AreEqual(TimeSpan.FromSeconds(90), budget.Status.ActiveTime);
    }

    [TestMethod]
    public void RecentProgressCanQualifyForTheFixedFinalWindowBeforeNinetySeconds()
    {
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        budget.BeginAttempt();
        clock.Advance(60_000);
        budget.RecordProgress(8);
        Assert.IsFalse(budget.Status.Extended);
        Assert.IsTrue(budget.GrantFinalGrace());
        clock.Advance(29_999);
        budget.RecordProgress(16);
        Assert.IsFalse(budget.GrantFinalGrace());
        Assert.IsNull(budget.Status.Timeout);
        clock.Advance(1);
        Assert.AreEqual(SoulseekTransferTimeout.FinalWindow, budget.Status.Timeout);
    }
}

internal sealed class ManualTransferClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public void Advance(int milliseconds) => Interlocked.Add(ref _ticks, TimeSpan.FromMilliseconds(milliseconds).Ticks);
}
