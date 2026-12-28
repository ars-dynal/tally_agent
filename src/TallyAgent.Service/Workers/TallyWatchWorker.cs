using TallyAgent.Core;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Notifications;
using TallyAgent.Core.Sync;
using TallyAgent.Core.Tally;

namespace TallyAgent.Service.Workers;

/// <summary>
/// TALLY WATCH (2.6.0). Looks at Tally on its own timer, between syncs.
///
/// Until 2.5.4 the agent looked at Tally only when a sync started. If Tally had
/// been closed in the afternoon, nobody knew until the evening sync failed, and
/// the mail about it came in the next hourly summary, after the fact. Twenty-six
/// such reports between 11 Nov and 21 Dec 2026.
///
/// Every few minutes (setting tallyCheckMinutes) this worker tests whether Tally
/// is answering. Close to a scheduled sync it also checks that the company is
/// loaded. When Tally is not ready and a sync is near, an alert goes out at once
/// (settings tallyAlertMinutesBefore, default 60 and 30 minutes before), saying
/// which sync is at risk and what to do. When Tally is ready again, one short
/// "Tally is back". The decisions are TallyWatchPlanner.Observe; this class only
/// looks, records and sends.
///
/// LOAD ON TALLY. The routine look is a bare connection test: nothing is sent
/// to Tally. The company check is the same tiny "list of open companies"
/// request a sync starts with, and is made only near a sync or when something
/// is already wrong. While a sync is running the watch does not look at all.
/// </summary>
public sealed class TallyWatchWorker(
    AgentConfig config,
    TallyClient tally,
    TallyWatchState watch,
    TallyWatchNotifier notifier,
    AgentState state,
    ILogger<TallyWatchWorker> log) : BackgroundService
{
    private const string CheckTrigger = "check-tally";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Let the service (and, after a reboot, Tally) settle first.
        await SafeDelay(TimeSpan.FromSeconds(30), ct);
        log.LogInformation(
            "Tally watch started: looking every {Every} min; alerts {Leads} min before a scheduled sync ({On})",
            config.Notifications.TallyCheckMinutes,
            string.IsNullOrWhiteSpace(config.Notifications.TallyAlertMinutesBefore)
                ? "none" : config.Notifications.TallyAlertMinutesBefore,
            config.Notifications.TallyWatchEnabled ? "on" : "OFF");

        var lastLook = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var asked = ConsumeTrigger();
                var every = TimeSpan.FromMinutes(Math.Clamp(config.Notifications.TallyCheckMinutes, 1, 60));
                if (config.Notifications.TallyWatchEnabled && (asked || DateTime.UtcNow - lastLook >= every))
                {
                    lastLook = DateTime.UtcNow;
                    await LookAsync(asked, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // The watch must never take the service down, and never go quiet for good.
                log.LogWarning("Tally watch: look skipped ({Msg})", ex.Message);
            }
            await SafeDelay(TimeSpan.FromSeconds(15), ct);
        }
    }

    private async Task LookAsync(bool asked, CancellationToken ct)
    {
        // A sync in progress is talking to Tally right now; it will report its
        // own trouble. Looking as well would only add a request.
        if (SyncIsRunning())
        {
            log.LogDebug("Tally watch: a sync is running, not looking");
            return;
        }

        var n = config.Notifications;
        var now = DateTime.Now;
        var times = SyncSchedule.ParseDailyTimes(config.Tally.DailySyncAt);
        DateTime? nextSlot = times.Count > 0 ? SyncSchedule.NextDailyRun(now, times) : null;
        var leads = TallyWatchPlanner.ParseThresholds(n.TallyAlertMinutesBefore) ?? [];
        var before = watch.Current;

        TallyReadiness readiness;
        var companyChecked = false;
        IReadOnlyList<string> companies = [];
        if (!await tally.IsListeningAsync(ct))
        {
            readiness = TallyReadiness.Closed;
        }
        else if (asked || TallyWatchPlanner.NeedsCompanyCheck(before, now, nextSlot, leads, n.TallyCheckMinutes))
        {
            var probe = await tally.ProbeAsync(ct);
            readiness = TallyWatchPlanner.Classify(probe.Ok, probe.Category);
            companyChecked = readiness != TallyReadiness.Unknown;
            companies = probe.Companies;
        }
        else
        {
            readiness = TallyReadiness.Ready;       // the port answers; the company was not asked for
            companies = before.Companies;
        }

        // The heartbeat now carries the present state, not the state at the last sync.
        if (readiness != TallyReadiness.Unknown)
        {
            state.TallyConnected = readiness != TallyReadiness.Closed;
            if (companyChecked || readiness == TallyReadiness.Closed)
                state.TallyCompanyOpen = readiness == TallyReadiness.Ready;
        }

        TallyWatchPlanner.WatchOutcome outcome = TallyWatchPlanner.WatchOutcome.Nothing;
        watch.Update(s => outcome = TallyWatchPlanner.Observe(s, readiness, companyChecked, companies,
            DateTime.Now, nextSlot, leads, Environment.MachineName, config.Tally.Company,
            n.MissedSyncRetryMinutes, n.MissedSyncRetryWindowMinutes));

        if (before.Readiness != readiness && readiness != TallyReadiness.Unknown)
            log.LogInformation("Tally watch: Tally is now {State} (was {Was})",
                TallyWatchPlanner.StateName(readiness), before.State);

        if (outcome.RetryNow) watch.RequestRetryNow();
        if (outcome.Closed is { } closed)
            await notifier.ClosedAsync(closed, outcome.Key, CancellationToken.None);
        if (outcome.Back is { } back)
            await notifier.BackAsync(back, outcome.Key, CancellationToken.None);
    }

    private bool SyncIsRunning()
    {
        if (state.CurrentOperation.StartsWith("sync", StringComparison.OrdinalIgnoreCase)) return true;
        var p = SyncProgressStore.Read();
        return p is { Status: "running" }
            && DateTime.TryParse(p.UpdatedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var updated)
            && DateTime.UtcNow - updated.ToUniversalTime() < TimeSpan.FromMinutes(10);
    }

    /// <summary>"Check Tally now" in the Manager writes this file.</summary>
    private static bool ConsumeTrigger()
    {
        try
        {
            var path = Path.Combine(AgentInfo.TriggerDir, $"{CheckTrigger}.trigger");
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch { return false; }
    }

    private static async Task SafeDelay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }
}
