using TallyAgent.Core.Configuration;
using TallyAgent.Core.Data;
using TallyAgent.Core.Diagnostics;
using TallyAgent.Core.Sync;
using Xunit;

namespace TallyAgent.Core.Tests;

/// <summary>
/// Every sentence on the Manager's main screen (2.6.0). The screen before it
/// said "Healthy" from the last sync alone; these pin what it says about Tally
/// now, the next sync, and how far back the agent really reads.
/// </summary>
public class StatusBoardTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 15, 42, 0, DateTimeKind.Local);

    private static string Utc(DateTime local) =>
        DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("O");

    private static DateTime At(int h, int m, int day = 28) => new(2026, 12, day, h, m, 0, DateTimeKind.Local);

    private static AgentConfig Config(string dailyAt = "19:00, 21:30") => new()
    {
        Tally = { Company = "Dynalektric Equipment Pvt Ltd", DailySyncAt = dailyAt, IncrementalLookbackDays = 30 },
    };

    private static RunRecord Run(string status = "success", DateTime? finished = null) =>
        new("abc", "incremental", Utc((finished ?? At(15, 0)).AddMinutes(-4)), Utc(finished ?? At(15, 0)), status,
            "2026-11-28", "2026-12-28", 14, status == "success" ? 14 : 11, 1214,
            status == "success" ? null : "ledgers: Tally took too long to answer", null);

    private static TallyWatchSnapshot Watch(string state, DateTime checkedAt, DateTime? since = null) => new()
    {
        State = state, CompanyChecked = true, CheckedUtc = Utc(checkedAt),
        Companies = state == "ready" ? ["Dynalektric Equipment Pvt Ltd"] : [],
        NotReadySinceUtc = since is { } s ? Utc(s) : null,
    };

    private static StatusBoard Board(AgentConfig cfg, TallyWatchSnapshot? w, RunRecord? last = null,
        List<SyncCheckpoint>? cps = null, DateTime? now = null, bool? service = true,
        SyncProgressSnapshot? progress = null, QueueStats? queue = null) =>
        StatusBoardBuilder.Build(cfg, w, progress, last, cps ?? [], queue ?? new QueueStats(0, 0, 9, 0), service, now ?? Now);

    [Fact]
    public void AllWell_SaysTallyIsOpen_AndWhenTheNextSyncIs()
    {
        var b = Board(Config(), Watch("ready", At(15, 40)), Run());
        Assert.Equal("All well. Tally is open. The next sync is at 19:00 today.", b.Headline);
        Assert.Equal("good", b.Tone);
        Assert.Equal("Open", b.Tally.Value);
        Assert.Equal("Dynalektric Equipment Pvt Ltd", b.Tally.Line1);
        Assert.Equal("Checked 15:40, every 5 minutes", b.Tally.Line2);
        Assert.Equal("19:00 today", b.NextSync.Value);
        Assert.Equal("In 3 h 18 min", b.NextSync.Line1);
        Assert.Equal("Then 21:30 today with the night steps", b.NextSync.Line2);
        Assert.Equal("Completed", b.LastSync.Value);
        Assert.Equal("Today 15:00, took 4 min", b.LastSync.Line1);
        Assert.Equal("1,214 records, 31 days", b.LastSync.Line2);
        Assert.Equal("Up to date", b.Cloud.Value);
        Assert.Equal("", b.AlertLine);
    }

    [Fact]
    public void TallyClosedBeforeASync_IsTheHeadline_NotTheLastGoodRun()
    {
        var w = Watch("closed", At(18, 32), since: At(17, 20));
        w.SlotLocal = "2026-12-28 19:00";
        w.AlertsSent = [60, 30];
        w.AlertTimesLocal = ["18:00", "18:30"];
        var b = Board(Config(), w, Run(), now: At(18, 32));
        Assert.Equal("Tally is closed. The 19:00 sync will not run unless this is put right.", b.Headline);
        Assert.Equal("bad", b.Tone);
        Assert.Contains("open TallyPrime and load the company Dynalektric Equipment Pvt Ltd", b.Detail);
        Assert.Contains("checks again every 5 minutes", b.Detail);
        Assert.Equal("Alert sent at 18:00 and 18:30.", b.AlertLine);
        Assert.Equal("Closed", b.Tally.Value);
        Assert.Equal("Not answering since 17:20", b.Tally.Line1);
        Assert.Equal("19:00 today, at risk", b.NextSync.Value);
        Assert.Equal("In 28 minutes", b.NextSync.Line1);
        Assert.Equal("If still not ready: retry every 10 minutes until 20:30", b.NextSync.Line2);
    }

    [Fact]
    public void TallyClosedHoursBeforeASync_IsAWarning_NotAnAlarm()
    {
        var b = Board(Config(), Watch("closed", At(11, 0), since: At(10, 55)), Run(), now: At(11, 0));
        Assert.Equal("Tally is closed. The next sync is at 19:00 today.", b.Headline);
        Assert.Equal("warn", b.Tone);
        Assert.Equal("19:00 today", b.NextSync.Value);
    }

    [Fact]
    public void AMissedSyncBeingRetried_SaysWhenItTriesAgain()
    {
        var w = Watch("closed", At(19, 12), since: At(17, 20));
        w.RetrySlotLocal = "2026-12-28 19:00";
        w.NextRetryLocal = "2026-12-28 19:20";
        w.RetryUntilLocal = "2026-12-28 20:30";
        var b = Board(Config(), w, Run(), now: At(19, 12));
        Assert.Equal("Tally is closed. The 19:00 sync is waiting for it.", b.Headline);
        Assert.Equal("The sync starts by itself as soon as Tally is ready; next try 19:20, last try by 20:30.", b.AlertLine);
        Assert.Equal("19:00, waiting for Tally", b.NextSync.Value);
        Assert.Equal("Next try 19:20, last try by 20:30", b.NextSync.Line1);
        Assert.Equal("Then 21:30 today", b.NextSync.Line2);
    }

    [Fact]
    public void NoCompanyOpen_IsNotCalledClosed()
    {
        var b = Board(Config(), Watch("no_company", At(18, 40), since: At(18, 35)), Run(), now: At(18, 40));
        Assert.StartsWith("No company is open in Tally.", b.Headline);
        Assert.Contains("load the company", b.Detail);
        Assert.DoesNotContain("open TallyPrime", b.Detail);
        Assert.Equal("No company open", b.Tally.Value);
    }

    [Fact]
    public void AStoppedService_OutranksEverything()
    {
        var b = Board(Config(), Watch("ready", At(15, 40)), Run(), service: false);
        Assert.Equal("The agent service is stopped. Nothing syncs until it is started.", b.Headline);
        Assert.Equal("bad", b.Tone);
    }

    [Fact]
    public void AWatchThatStoppedReporting_SaysSo()
    {
        var b = Board(Config(), Watch("ready", At(13, 0)), Run());
        Assert.Equal("warn", b.Tally.Tone);
        Assert.Contains("The service is not reporting", b.Tally.Line2);
    }

    [Fact]
    public void BeforeTheFirstLook_NothingIsClaimed()
    {
        var b = Board(Config(), null, Run());
        Assert.Equal("Not checked yet", b.Tally.Value);
        Assert.Equal("All well. The next sync is at 19:00 today.", b.Headline);
    }

    [Fact]
    public void AFailedSync_KeepsItsReason()
    {
        var b = Board(Config(), Watch("ready", At(15, 40)), Run("failed"));
        Assert.StartsWith("The last sync failed.", b.Headline);
        Assert.Contains("ledgers: Tally took too long to answer", b.Detail);
        Assert.Equal("Failed", b.LastSync.Value);
        var p = Board(Config(), Watch("ready", At(15, 40)), Run("partial"));
        Assert.Equal("The last sync was incomplete: 3 of 14 datasets did not load.", p.Headline);
    }

    [Fact]
    public void ARunningSync_IsShownAsRunning()
    {
        var progress = new SyncProgressSnapshot
        {
            Status = "running", Operation = "full-year refresh 2026-04-01..2026-04-07", Rows = 5120,
            DatasetsDone = 14, DatasetsTotal = 14, StartedUtc = Utc(At(15, 30)),
        };
        var b = Board(Config(), Watch("ready", At(15, 25)), Run(), progress: progress);
        Assert.Equal("Running: re-reading the year, 2026-04-01 to 2026-04-07", b.Headline);
        Assert.Equal("busy", b.Tone);
        Assert.Equal("Running", b.LastSync.Value);
        Assert.Equal("good", b.Tally.Tone);           // not "stale" while a sync holds the line
    }

    [Fact]
    public void StuckUploads_AreNamed()
    {
        var b = Board(Config(), Watch("ready", At(15, 40)), Run(), queue: new QueueStats(3, 2, 0, 0));
        Assert.Equal("Uploads stuck", b.Cloud.Value);
        Assert.Equal("3 waiting to send", b.Cloud.Line1);
        Assert.StartsWith("2 stuck", b.Cloud.Line2);
    }

    // ── how far back the agent reads ────────────────────────────────────

    [Fact]
    public void Coverage_SaysWhatEverySyncReads()
    {
        var b = Board(Config(), null);
        Assert.Equal("Last 30 days, from 28 Nov", b.CoverDaily);
        var early = Board(Config(), null, now: new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Local));
        Assert.Equal("Last 30 days, from 5 Nov; and the whole of November until the 20th", early.CoverDaily);
    }

    [Fact]
    public void WholeYear_ShowsTheLastCompletePass()
    {
        var cps = new List<SyncCheckpoint>
        {
            new(SyncEngine.FullYearRefreshComplete, "c", "2026-04-01", "2026-11-27", null, Utc(At(2, 14)), true),
            new(SyncEngine.FullYearRefreshFrontier, "c", "2026-04-01", "2026-11-27", null, Utc(At(2, 14)), true),
        };
        var b = Board(Config(), null, cps: cps);
        Assert.Equal("1 Apr to 27 Nov, complete today 02:14", b.CoverYear);
        Assert.Equal("good", b.CoverYearTone);
    }

    [Fact]
    public void WholeYear_SaysWhenNoCompletePassHasRunLately()
    {
        var cps = new List<SyncCheckpoint>
        {
            new(SyncEngine.FullYearRefreshComplete, "c", "2026-04-01", "2026-11-20", null, Utc(At(22, 5, day: 21)), true),
            new(SyncEngine.FullYearRefreshFrontier, "c", "2026-04-01", "2026-06-30", null, Utc(At(22, 30, day: 27)), false),
        };
        var b = Board(Config(), null, cps: cps);
        Assert.Equal("1 Apr to 20 Nov, complete 21 Dec 22:05; the pass in progress has reached 30 Jun. " +
                     "No complete pass since.", b.CoverYear);
        Assert.Equal("warn", b.CoverYearTone);
    }

    [Fact]
    public void WholeYear_AfterUpgrade_DoesNotCallTheOldOneDayReadsComplete()
    {
        // What 2.5.4 leaves behind: a frontier marked done after reading one day.
        var cps = new List<SyncCheckpoint>
        {
            new(SyncEngine.FullYearRefreshFrontier, "c", "2026-04-01", "2026-11-26", null, Utc(At(21, 40, day: 27)), true),
        };
        var b = Board(Config(), null, cps: cps);
        Assert.StartsWith("No complete pass yet with this version.", b.CoverYear);
        Assert.Equal("warn", b.CoverYearTone);
    }

    [Fact]
    public void MonthEnd_ShowsTheMonthsHeld()
    {
        var cps = new List<SyncCheckpoint>
        {
            new(SyncEngine.MonthEndCheckpointPrefix + "2026-04-30", "c", null, null, null, Utc(At(21, 40, day: 20)), true),
            new(SyncEngine.MonthEndCheckpointPrefix + "2026-11-30", "c", null, null, null, Utc(At(21, 44, day: 27)), true),
        };
        Assert.Equal("Apr to Nov 2026, last read yesterday 21:44", Board(Config(), null, cps: cps).CoverMonthEnd);
        Assert.Equal("None yet", Board(Config(), null).CoverMonthEnd);
    }

    [Fact]
    public void AScheduleWithNoNightSync_IsCalledOut()
    {
        Assert.Equal("", Board(Config(), null).CoverWarning);
        var b = Board(Config("11:00, 19:00"), null);
        Assert.StartsWith("No sync is scheduled between 21:00 and 07:00", b.CoverWarning);
        Assert.Equal("", Board(Config(""), null).CoverWarning);       // interval schedule: syncs fall in the window
    }

    [Fact]
    public void AnIntervalSchedule_HasNoFixedNextTime()
    {
        var cfg = Config("");
        cfg.Tally.SyncFrequencyMinutes = 60;
        var b = Board(cfg, Watch("ready", At(15, 40)), Run());
        Assert.Equal("Every 1 hour", b.NextSync.Value);
        Assert.Equal("All well. Tally is open.", b.Headline);
    }
}
