using TallyAgent.Core.Notifications;
using TallyAgent.Core.Sync;
using Xunit;

namespace TallyAgent.Core.Tests;

/// <summary>
/// The Tally watch (2.6.0). Until 2.5.4 "Tally is closed" reached people in the
/// hourly summary, after the sync had already failed. These tests pin the rule
/// that replaces it: warn BEFORE the sync, once per lead time, say when Tally is
/// back, retry a sync that found Tally closed, and say once when it was missed.
/// </summary>
public class TallyWatchTests
{
    private static readonly List<int> Leads = [60, 30];
    private static readonly DateTime Slot = new(2026, 12, 28, 19, 0, 0);
    private static readonly DateTime Next = new(2026, 12, 28, 21, 30, 0);

    private static DateTime At(int h, int m) => new(2026, 12, 28, h, m, 0);

    private static TallyWatchPlanner.WatchOutcome Look(TallyWatchSnapshot s, TallyReadiness r, DateTime now,
        DateTime? slot = null, bool company = true) =>
        TallyWatchPlanner.Observe(s, r, company, r == TallyReadiness.Ready ? ["Dynalektric"] : [],
            now, slot ?? Slot, Leads, "TALLY-SERVER-01", "Dynalektric", 10, 90);

    // ── lead times ──────────────────────────────────────────────────────

    [Fact]
    public void Thresholds_AreParsedLargestFirst_AndRejectNonsense()
    {
        Assert.Equal(new List<int> { 60, 30 }, TallyWatchPlanner.ParseThresholds("30, 60"));
        Assert.Equal(new List<int> { 45 }, TallyWatchPlanner.ParseThresholds("45,45"));
        Assert.Empty(TallyWatchPlanner.ParseThresholds("")!);
        Assert.Null(TallyWatchPlanner.ParseThresholds("60,soon"));
        Assert.Null(TallyWatchPlanner.ParseThresholds("0"));
        Assert.Null(TallyWatchPlanner.ParseThresholds("9999"));
    }

    [Fact]
    public void NoAlert_WhileTheSyncIsMoreThanAnHourAway()
    {
        Assert.Null(TallyWatchPlanner.AlertDue(At(17, 30), Slot, Leads, []));
    }

    [Fact]
    public void Alert_AtSixtyMinutes_ThenAtThirty_ThenNoMore()
    {
        Assert.Equal(60, TallyWatchPlanner.AlertDue(At(18, 0), Slot, Leads, []));
        Assert.Null(TallyWatchPlanner.AlertDue(At(18, 15), Slot, Leads, [60]));
        Assert.Equal(30, TallyWatchPlanner.AlertDue(At(18, 30), Slot, Leads, [60]));
        Assert.Null(TallyWatchPlanner.AlertDue(At(18, 50), Slot, Leads, [60, 30]));
    }

    [Fact]
    public void ServiceStartedTwentyMinutesBefore_SendsOneAlert_NotTwo()
    {
        Assert.Equal(30, TallyWatchPlanner.AlertDue(At(18, 40), Slot, Leads, []));
        Assert.Equal(new List<int> { 60, 30 }, TallyWatchPlanner.Reached(At(18, 40), Slot, Leads));
    }

    [Fact]
    public void NoAlert_OnceTheSyncTimeHasPassed()
    {
        Assert.Null(TallyWatchPlanner.AlertDue(At(19, 0), Slot, Leads, []));
        Assert.Null(TallyWatchPlanner.AlertDue(At(19, 5), Slot, Leads, []));
    }

    // ── what a probe means ──────────────────────────────────────────────

    [Fact]
    public void ABusyTally_IsNotAClosedTally()
    {
        Assert.Equal(TallyReadiness.Ready, TallyWatchPlanner.Classify(true, null));
        Assert.Equal(TallyReadiness.Closed, TallyWatchPlanner.Classify(false, ErrorCategory.TallyNotRunning));
        Assert.Equal(TallyReadiness.NoCompany, TallyWatchPlanner.Classify(false, ErrorCategory.TallyCompanyNotOpen));
        Assert.Equal(TallyReadiness.WrongCompany, TallyWatchPlanner.Classify(false, ErrorCategory.TallyCompanyMismatch));
        Assert.Equal(TallyReadiness.Unknown, TallyWatchPlanner.Classify(false, ErrorCategory.TallyTimeout));
        Assert.Equal(TallyReadiness.Unknown, TallyWatchPlanner.Classify(false, ErrorCategory.TallyBusy));
        Assert.False(TallyWatchPlanner.IsNotReady(TallyReadiness.Unknown));
    }

    // ── the whole evening, look by look ─────────────────────────────────

    [Fact]
    public void ClosedAllEvening_TwoAlertsBeforeTheSync_AndNothingInBetween()
    {
        var s = new TallyWatchSnapshot();
        Assert.Null(Look(s, TallyReadiness.Closed, At(17, 20)).Closed);          // too early
        var first = Look(s, TallyReadiness.Closed, At(18, 0));
        Assert.NotNull(first.Closed);
        Assert.Equal("Tally is closed: the 19:00 sync is at risk", first.Closed!.Title);
        Assert.Contains("since 17:20", first.Closed.Body);
        Assert.Contains("19:00 today, in 1 hour", first.Closed.Body);
        Assert.Contains("load the company Dynalektric", first.Closed.Body);
        Assert.Contains("every 10 minutes until 20:30", first.Closed.Body);
        Assert.Equal("sync 28-Dec 19:00 (60 min before, 18:00)", first.Key);

        Assert.Null(Look(s, TallyReadiness.Closed, At(18, 5)).Closed);
        Assert.Null(Look(s, TallyReadiness.Closed, At(18, 25)).Closed);
        var second = Look(s, TallyReadiness.Closed, At(18, 30));
        Assert.NotNull(second.Closed);
        Assert.Equal("sync 28-Dec 19:00 (30 min before, 18:30)", second.Key);
        Assert.Null(Look(s, TallyReadiness.Closed, At(18, 35)).Closed);
        Assert.Null(Look(s, TallyReadiness.Closed, At(18, 55)).Closed);
        Assert.Equal(new List<string> { "18:00", "18:30" }, s.AlertTimesLocal);
        Assert.Equal("closed", s.State);
    }

    [Fact]
    public void TallyOpenedAfterAnAlert_SaysBackOnce()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 0));
        var back = Look(s, TallyReadiness.Ready, At(18, 10));
        Assert.NotNull(back.Back);
        Assert.Equal("Tally is back: the 19:00 sync will run", back.Back!.Title);
        Assert.Null(Look(s, TallyReadiness.Ready, At(18, 15)).Back);
        Assert.Null(Look(s, TallyReadiness.Ready, At(18, 30)).Closed);
        Assert.Null(s.NotReadySinceUtc);
    }

    [Fact]
    public void Back_IsNeverSaidOnAPortTestAlone()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 0));
        Assert.Null(Look(s, TallyReadiness.Ready, At(18, 10), company: false).Back);
        Assert.NotNull(Look(s, TallyReadiness.Ready, At(18, 15), company: true).Back);
    }

    [Fact]
    public void ClosedAgainAfterBack_AlertsOnceMore()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 0));
        Look(s, TallyReadiness.Closed, At(18, 30));
        Assert.NotNull(Look(s, TallyReadiness.Ready, At(18, 35)).Back);
        var again = Look(s, TallyReadiness.Closed, At(18, 45));
        Assert.NotNull(again.Closed);
        Assert.Equal("sync 28-Dec 19:00 (30 min before, 18:45)", again.Key);   // its own key: not throttled as a repeat
        Assert.Contains("in 15 minutes", again.Closed!.Body);
        Assert.Null(Look(s, TallyReadiness.Closed, At(18, 50)).Closed);
    }

    [Fact]
    public void NeverClosed_NeverMailed()
    {
        var s = new TallyWatchSnapshot();
        foreach (var m in new[] { 0, 5, 10, 30, 55 })
        {
            var o = Look(s, TallyReadiness.Ready, At(18, m));
            Assert.Null(o.Closed);
            Assert.Null(o.Back);
        }
    }

    [Fact]
    public void NoCompanyOpen_SaysSo_NotThatTallyIsClosed()
    {
        var s = new TallyWatchSnapshot();
        var o = Look(s, TallyReadiness.NoCompany, At(18, 0));
        Assert.Equal("No company is open in Tally: the 19:00 sync is at risk", o.Closed!.Title);
        Assert.Contains("Tally is open but no company is loaded", o.Closed.Body);
        Assert.Equal("no_company", s.State);
    }

    [Fact]
    public void ABusyAnswer_ChangesNothing()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Ready, At(17, 55));
        var o = Look(s, TallyReadiness.Unknown, At(18, 0));
        Assert.Null(o.Closed);
        Assert.Equal("ready", s.State);
    }

    [Fact]
    public void ANewSync_StartsWithACleanSlate()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 0));
        Look(s, TallyReadiness.Closed, At(18, 30));
        // 19:00 has passed, the watch now looks towards 21:30 and Tally is still closed
        Assert.Null(Look(s, TallyReadiness.Closed, At(19, 40), Next).Closed);     // 110 min away
        var o = Look(s, TallyReadiness.Closed, At(20, 30), Next);
        Assert.Equal("Tally is closed: the 21:30 sync is at risk", o.Closed!.Title);
    }

    [Fact]
    public void TallyOpenedJustBeforeTheSync_BackIsStillSaid_AtTheNextLook()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 30));
        // opened 18:58, the sync ran at 19:00; the next look is at 19:02
        var o = Look(s, TallyReadiness.Ready, At(19, 2), Next);
        Assert.Equal("Tally is back: the next sync is at 21:30 today", o.Back!.Title);
        Assert.Null(Look(s, TallyReadiness.Ready, At(19, 7), Next).Back);
    }

    // ── a sync that found Tally closed ──────────────────────────────────

    [Fact]
    public void MissedSync_IsRetriedEveryTenMinutes_UntilNinetyMinutesAfter()
    {
        var d = TallyWatchPlanner.AfterMiss(At(19, 0), Slot, Next, 10, 90);
        Assert.True(d.Retry);
        Assert.Equal(At(19, 10), d.RetryAtLocal);
        Assert.Equal(At(20, 30), d.RetryUntilLocal);
        Assert.True(TallyWatchPlanner.AfterMiss(At(20, 20), Slot, Next, 10, 90).Retry);
        Assert.False(TallyWatchPlanner.AfterMiss(At(20, 21), Slot, Next, 10, 90).Retry);
        Assert.False(TallyWatchPlanner.AfterMiss(At(20, 30), Slot, Next, 10, 90).Retry);
    }

    [Fact]
    public void Retry_NeverRunsIntoTheNextScheduledSync()
    {
        var close = new DateTime(2026, 12, 28, 19, 30, 0);
        Assert.True(TallyWatchPlanner.AfterMiss(At(19, 10), Slot, close, 10, 90).Retry);
        Assert.False(TallyWatchPlanner.AfterMiss(At(19, 20), Slot, close, 10, 90).Retry);
    }

    [Fact]
    public void RetryPeriodZero_MeansNoRetry()
    {
        Assert.False(TallyWatchPlanner.AfterMiss(At(19, 0), Slot, Next, 10, 0).Retry);
    }

    [Fact]
    public void WhileASyncIsBeingRetried_TheWatchOnlyWakesIt()
    {
        var s = new TallyWatchSnapshot();
        Look(s, TallyReadiness.Closed, At(18, 30));
        s.RetrySlotLocal = TallyWatchPlanner.SlotKey(Slot);
        var still = Look(s, TallyReadiness.Closed, At(19, 15), Next);
        Assert.False(still.RetryNow);
        Assert.Null(still.Closed);
        var open = Look(s, TallyReadiness.Ready, At(19, 20), Next);
        Assert.True(open.RetryNow);
        Assert.Null(open.Back);                    // the sync worker says "starting now"
        Assert.False(Look(s, TallyReadiness.Ready, At(19, 20), Next, company: false).RetryNow);
    }

    [Fact]
    public void AfterAMissedSync_LaterSyncsAreQuiet_UntilTallyIsSeenAgain()
    {
        var s = new TallyWatchSnapshot { QuietSinceMiss = true, LastMissedSlotLocal = TallyWatchPlanner.SlotKey(Slot) };
        Assert.Null(Look(s, TallyReadiness.Closed, At(20, 30), Next).Closed);
        Assert.Null(Look(s, TallyReadiness.Closed, At(21, 0), Next).Closed);
        var back = Look(s, TallyReadiness.Ready, At(21, 5), Next);
        Assert.Equal("Tally is back: the next sync is at 21:30 today", back.Back!.Title);
        Assert.False(s.QuietSinceMiss);
        Assert.Null(Look(s, TallyReadiness.Ready, At(21, 10), Next).Back);
        // and from here on the watch warns again
        var o = Look(s, TallyReadiness.Closed, At(21, 15), Next);
        Assert.Equal("Tally is closed: the 21:30 sync is at risk", o.Closed!.Title);
    }

    [Fact]
    public void MissedMessage_SaysWhenTheNextSyncIs()
    {
        var m = TallyWatchPlanner.MissedMessage(TallyReadiness.Closed, "TALLY-SERVER-01", "Dynalektric",
            At(20, 30), Slot, Next);
        Assert.Equal("The 19:00 sync was missed: Tally stayed closed", m.Title);
        Assert.Contains("from 19:00 to 20:30", m.Body);
        Assert.Contains("next sync is at 21:30 today", m.Body);
        var late = TallyWatchPlanner.BackMessage("TALLY-SERVER-01", At(19, 40), Slot, startingNow: true);
        Assert.Equal("Tally is back: the 19:00 sync is starting now", late.Title);
    }

    // ── when the company has to be asked for ────────────────────────────

    [Fact]
    public void TheCompanyIsAskedFor_OnlyNearASync_OrWhenSomethingIsWrong()
    {
        var calm = new TallyWatchSnapshot { State = "ready" };
        Assert.False(TallyWatchPlanner.NeedsCompanyCheck(calm, At(11, 0), Slot, Leads, 5));
        Assert.False(TallyWatchPlanner.NeedsCompanyCheck(calm, At(17, 50), Slot, Leads, 5));
        Assert.True(TallyWatchPlanner.NeedsCompanyCheck(calm, At(17, 55), Slot, Leads, 5));
        Assert.True(TallyWatchPlanner.NeedsCompanyCheck(calm, At(18, 40), Slot, Leads, 5));
        Assert.True(TallyWatchPlanner.NeedsCompanyCheck(new TallyWatchSnapshot { State = "closed" }, At(11, 0), Slot, Leads, 5));
        Assert.True(TallyWatchPlanner.NeedsCompanyCheck(
            new TallyWatchSnapshot { State = "ready", RetrySlotLocal = "2026-12-28 19:00" }, At(19, 20), Next, Leads, 5));
        Assert.False(TallyWatchPlanner.NeedsCompanyCheck(calm, At(11, 0), null, Leads, 5));
    }

    // ── wording ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, "1 minute")]
    [InlineData(28, "28 minutes")]
    [InlineData(60, "1 hour")]
    [InlineData(65, "1 h 5 min")]
    [InlineData(120, "2 hours")]
    public void DurationsReadLikeASentence(int minutes, string expected)
    {
        Assert.Equal(expected, TallyWatchPlanner.InWords(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void TomorrowIsCalledTomorrow()
    {
        var slot = new DateTime(2026, 12, 29, 8, 30, 0);
        Assert.Equal("08:30 tomorrow", TallyWatchPlanner.When(slot, At(23, 0)));
        Assert.Equal("19:00 today", TallyWatchPlanner.When(Slot, At(18, 0)));
        Assert.Equal("19:00 on 31 Dec", TallyWatchPlanner.When(new DateTime(2026, 12, 31, 19, 0, 0), At(18, 0)));
    }

    // ── the file the Manager reads ──────────────────────────────────────

    [Fact]
    public void TheSnapshot_SurvivesAServiceRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tally-watch-{Guid.NewGuid():N}.json");
        try
        {
            var first = new TallyWatchState(path);
            first.Update(s => { s.State = "closed"; s.SlotLocal = "2026-12-28 19:00"; s.AlertsSent.Add(60); });
            var second = new TallyWatchState(path);          // the service started again
            Assert.Equal("closed", second.Current.State);
            Assert.Equal(new List<int> { 60 }, second.Current.AlertsSent);
            Assert.Null(TallyWatchPlanner.AlertDue(At(18, 10), Slot, Leads, second.Current.AlertsSent));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RetryNow_IsConsumedOnce()
    {
        var state = new TallyWatchState(load: false, path: Path.Combine(Path.GetTempPath(), $"tw-{Guid.NewGuid():N}.json"));
        Assert.False(state.ConsumeRetryNow());
        state.RequestRetryNow();
        Assert.True(state.ConsumeRetryNow());
        Assert.False(state.ConsumeRetryNow());
    }
}
