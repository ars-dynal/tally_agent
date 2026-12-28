using TallyAgent.Core;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Data;
using TallyAgent.Core.Notifications;
using TallyAgent.Core.Sync;
using TallyAgent.Core.Tally;

namespace TallyAgent.Service.Workers;

/// <summary>
/// Extraction loop: runs a sync cycle every syncFrequencyMinutes, plus
/// immediately when a "sync-now.trigger" file appears (written by the
/// manager app / CLI). Extraction is fully decoupled from upload.
///
/// 2.6.0: a SCHEDULED sync that finds Tally closed is no longer simply lost
/// until the next scheduled time. It is tried again every few minutes for a
/// period after its time (settings missedSyncRetryMinutes and
/// missedSyncRetryWindowMinutes); when Tally answers, it runs late; when the
/// period ends, one "sync missed" alert goes out. A saved change of schedule
/// is picked up without a restart.
/// </summary>
public sealed class SyncWorker(
    AgentConfig config,
    SyncEngine engine,
    SyncCoordinator coordinator,
    TallyClient tally,
    ErrorReporter errors,
    CheckpointRepository checkpoints,
    RunHistoryRepository runs,
    RunAlerter alerter,
    BatchQueueRepository queue,
    AgentState state,
    TallyWatchState watch,
    TallyWatchNotifier watchNotifier,
    ILogger<SyncWorker> log) : BackgroundService
{
    private bool Daily => SyncSchedule.ParseDailyAt(config.Tally.DailySyncAt) is not null;

    /// <summary>The retry-and-alert behaviour applies to a daily schedule with the
    /// Tally watch on. An interval schedule tries again at its next interval anyway.</summary>
    private bool WatchApplies => Daily && config.Notifications.TallyWatchEnabled;

    private DateTime NextScheduledUtc() =>
        SyncSchedule.NextRunUtc(DateTime.UtcNow, config.Tally.DailySyncAt, config.Tally.SyncFrequencyMinutes);

    private static DateTime LocalToUtc(DateTime local) =>
        DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        log.LogInformation("SyncWorker started: {Schedule}, lookback {L} days",
            SyncSchedule.Describe(config.Tally.DailySyncAt, config.Tally.SyncFrequencyMinutes),
            config.Tally.IncrementalLookbackDays);

        // Say once whether anybody would actually be told about a failure.
        alerter.LogChannelStatus();

        // Small startup delay so boot-time services (incl. Tally) settle first.
        await SafeDelay(TimeSpan.FromSeconds(20), ct);

        // Interval schedule: first cycle immediately. Daily schedule: wait for the
        // slot -- a service restart at 11:00 must not read half a day's books.
        var nextRun = Daily ? NextScheduledUtc() : DateTime.UtcNow;
        if (Daily) log.LogInformation("First scheduled sync at {Next:HH:mm:ss} UTC", nextRun);

        // A retry left over from before a restart is not resumed: the schedule
        // decides from here, and the watch file must not say otherwise.
        watch.Update(s => { s.RetrySlotLocal = null; s.RetryUntilLocal = null; s.NextRetryLocal = null; });

        // The scheduled time a late (retried) sync belongs to; null when the
        // next attempt is an ordinary scheduled one.
        DateTime? retrySlotLocal = null;
        var seenConfig = state.ConfigGeneration;

        while (!ct.IsCancellationRequested)
        {
            await CheckForStallOrBacklogAsync(ct);

            // Settings were saved and applied (ConfigWatchWorker): the schedule
            // may have changed, so work the next time out again.
            if (state.ConfigGeneration != seenConfig)
            {
                seenConfig = state.ConfigGeneration;
                if (retrySlotLocal is null)
                {
                    nextRun = NextScheduledUtc();
                    log.LogInformation("Settings changed: {Schedule}; next scheduled sync at {Local:dd MMM HH:mm} local",
                        SyncSchedule.Describe(config.Tally.DailySyncAt, config.Tally.SyncFrequencyMinutes),
                        nextRun.ToLocalTime());
                }
            }

            var forceFull = ConsumeTrigger("force-full");
            var manual = ConsumeTrigger("sync-now") || forceFull;
            // The watch saw Tally come back while a missed sync waits to retry.
            var woken = watch.ConsumeRetryNow() && retrySlotLocal is not null;
            if (DateTime.UtcNow >= nextRun || manual || woken)
            {
                // The scheduled time this attempt belongs to. Null for "Sync now",
                // unless a missed sync is waiting to retry: then "Sync now" IS that
                // retry, a little early. A full re-extract always goes its own way.
                DateTime? slotLocal = forceFull ? null
                    : retrySlotLocal ?? (manual || !Daily ? null : nextRun.ToLocalTime());
                DateTime? retryAtUtc = null;
                // Provisional (in case the cycle crashes before the finally
                // below); the real next-run time is computed AFTER the cycle
                // ends so Tally always gets a full idle interval between cycles.
                nextRun = NextScheduledUtc();
                state.LastAttemptedSyncUtc = DateTime.UtcNow.ToString("O");
                try
                {
                    var probe = await tally.ProbeAsync(ct);
                    state.TallyConnected = probe.Ok || probe.Category
                        is Core.Notifications.ErrorCategory.TallyCompanyNotOpen
                        or Core.Notifications.ErrorCategory.TallyCompanyMismatch;
                    state.TallyCompanyOpen = probe.Ok;

                    // ── 2.6.0: a scheduled sync and Tally is not ready ────────
                    var readiness = TallyWatchPlanner.Classify(probe.Ok, probe.Category);
                    if (slotLocal is { } slot && WatchApplies && TallyWatchPlanner.IsNotReady(readiness))
                    {
                        retryAtUtc = await HandleTallyNotReadyAsync(slot, readiness, retrySlotLocal is null);
                        retrySlotLocal = retryAtUtc is null ? null : slot;
                        continue;                       // no run; the finally sets the next time
                    }
                    if (retrySlotLocal is { } late && probe.Ok && !forceFull)
                    {
                        // Tally is back inside the retry period: say so, then run.
                        var back = TallyWatchPlanner.BackMessage(Environment.MachineName, DateTime.Now, late, startingNow: true);
                        await watchNotifier.BackAsync(back, TallyWatchPlanner.AlertKey(late, $"back, late {DateTime.Now:HH:mm}"), CancellationToken.None);
                    }
                    if (retrySlotLocal is not null)
                    {
                        // Whatever runs now (the late sync, or "Sync now") ends the retry.
                        retrySlotLocal = null;
                        watch.Update(s =>
                        {
                            s.RetrySlotLocal = null; s.RetryUntilLocal = null; s.NextRetryLocal = null;
                            if (probe.Ok)
                            {
                                s.State = "ready"; s.CompanyChecked = true; s.NotReadySinceUtc = null;
                                s.LastReadyUtc = DateTime.UtcNow.ToString("O"); s.QuietSinceMiss = false;
                            }
                        });
                    }

                    // Say WHY the mode was chosen. Without this line, a walk
                    // that had completed 85/85 windows but never latched its
                    // checkpoint looked identical to one that had never run,
                    // and it took a code read to tell them apart.
                    var company = ResolvedCompany(probe);
                    var voucherCp = checkpoints.Get("_vouchers_window", company);
                    var mode = forceFull ? "full-forced"
                        : manual ? "manual"
                        : voucherCp is { FullSyncDone: true } ? "incremental" : "full";
                    log.LogInformation(
                        "Sync mode '{Mode}' for company '{Company}': FullSyncDone={Done}, " +
                        "frontier={Frontier}, covered-to={To}{Checkpoint}",
                        mode, company, voucherCp?.FullSyncDone,
                        voucherCp?.LastFromDate ?? "none", voucherCp?.LastToDate ?? "none",
                        voucherCp is null ? " (NO CHECKPOINT ROW - first run, or the company key does not match)" : "");

                    // Phase C: THE authoritative exclusion. Zero-wait — a second
                    // request while a run is active never starts extraction; it
                    // reports sync_already_running with the active run's id.
                    var runId = Guid.NewGuid().ToString("N")[..12];
                    var lease = await coordinator.TryAcquireAsync(mode, runId, TimeSpan.Zero, ct);
                    if (!lease.Acquired)
                    {
                        var active = lease.ActiveRun;
                        log.LogWarning("{Status}: run {ActiveId} ({Kind}) is active in process {Pid} — not starting another",
                            SyncAcquireResult.AlreadyRunning,
                            active?.RunId ?? "unknown", active?.Kind ?? "unknown", active?.ProcessId ?? 0);
                        state.CurrentOperation = $"{SyncAcquireResult.AlreadyRunning} ({active?.RunId ?? "unknown"})";
                        continue;
                    }

                    state.CurrentOperation = $"sync ({mode})";
                    SyncResult result;
                    try
                    {
                        result = await engine.RunCycleAsync(mode, probe, ct);
                    }
                    finally
                    {
                        coordinator.Release();
                    }

                    if (result.Status == "failed" && result.Errors.Count > 0)
                        log.LogWarning("Sync cycle failed: {Errors}", string.Join("; ", result.Errors));

                    // Tell somebody. Both September incidents were found by a
                    // person opening a console; nothing reached anyone.
                    var finished = runs.Latest();
                    if (finished is not null && finished.SyncId == result.SyncId)
                    {
                        if (finished.Status == "failed")
                            await alerter.RunFailedAsync(finished, CancellationToken.None);
                        else if (finished.Status == "partial" ||
                                 finished.DatasetsSucceeded < finished.DatasetsAttempted)
                            await alerter.RunIncompleteAsync(finished, CancellationToken.None);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    log.LogError(ex, "Sync cycle crashed");
                    await errors.ReportAsync(ErrorCategory.UnexpectedException, ErrorSeverity.Critical,
                        $"Sync cycle crashed: {ex.Message}", ex.StackTrace,
                        operation: engine.CurrentOperation, ct: CancellationToken.None);
                }
                finally
                {
                    state.CurrentOperation = "idle";
                    // v2.0.5: schedule from the END of the cycle, not the start.
                    // v2.0.4 computed nextRun before running, so any cycle longer
                    // than the interval was followed by another one immediately —
                    // Tally never got an idle gap during office hours.
                    if (retryAtUtc is { } retryAt)
                    {
                        nextRun = retryAt;
                        log.LogInformation("Tally is not ready; trying the sync again at {Local:HH:mm} local", nextRun.ToLocalTime());
                    }
                    else
                    {
                        nextRun = NextScheduledUtc();
                        log.LogInformation("Next scheduled sync at {Next:HH:mm:ss} UTC ({Local:dd MMM HH:mm} local)", nextRun, nextRun.ToLocalTime());
                    }
                }
            }

            await SafeDelay(TimeSpan.FromSeconds(5), ct); // trigger poll granularity
        }
    }

    /// <summary>
    /// A scheduled sync is due and Tally is closed (or the company is not open).
    /// Returns when to try again (UTC), or null when the sync is given up: the
    /// retry period is over, or the next scheduled sync is nearer than a retry.
    /// No run is started, so the run history holds no "failed" row for a sync
    /// that never began; the one "sync missed" alert says it instead.
    /// </summary>
    private async Task<DateTime?> HandleTallyNotReadyAsync(DateTime slot, TallyReadiness readiness,
        bool firstAttempt)
    {
        var n = config.Notifications;
        var now = DateTime.Now;
        var nextSlot = SyncSchedule.NextDailyRun(now, SyncSchedule.ParseDailyTimes(config.Tally.DailySyncAt));
        var decision = TallyWatchPlanner.AfterMiss(now, slot, nextSlot,
            n.MissedSyncRetryMinutes, n.MissedSyncRetryWindowMinutes);
        var state_ = TallyWatchPlanner.StateName(readiness);

        if (decision.Retry)
        {
            if (firstAttempt)
                log.LogWarning("The {Slot:HH:mm} sync cannot start: Tally is not ready ({State}). " +
                               "Trying again every {Every} min until {Until:HH:mm}.",
                    slot, state_, n.MissedSyncRetryMinutes, decision.RetryUntilLocal);
            watch.Update(s =>
            {
                if (s.NotReadySinceUtc is null) s.NotReadySinceUtc = DateTime.UtcNow.ToString("O");
                s.State = state_;
                s.CompanyChecked = true;
                s.CheckedUtc = DateTime.UtcNow.ToString("O");
                s.RetrySlotLocal = TallyWatchPlanner.SlotKey(slot);
                s.RetryUntilLocal = TallyWatchPlanner.SlotKey(decision.RetryUntilLocal);
                s.NextRetryLocal = TallyWatchPlanner.SlotKey(decision.RetryAtLocal);
            });
            return LocalToUtc(decision.RetryAtLocal);
        }

        watch.Update(s =>
        {
            s.State = state_;
            s.CompanyChecked = true;
            s.CheckedUtc = DateTime.UtcNow.ToString("O");
            s.RetrySlotLocal = null; s.RetryUntilLocal = null; s.NextRetryLocal = null;
            s.LastMissedSlotLocal = TallyWatchPlanner.SlotKey(slot);
            s.QuietSinceMiss = true;
        });
        var missed = TallyWatchPlanner.MissedMessage(readiness, Environment.MachineName, config.Tally.Company,
            now, slot, nextSlot);
        await watchNotifier.MissedAsync(missed, TallyWatchPlanner.AlertKey(slot, "missed"), CancellationToken.None);
        return null;
    }

    private string ResolvedCompany(TallyProbeResult probe) =>
        !string.IsNullOrWhiteSpace(config.Tally.Company) ? config.Tally.Company
        : probe.Companies.Count > 0 ? probe.Companies[0] : "";

    /// <summary>
    /// The two failures nobody was told about: a run that hangs with no
    /// progress, and a queue that stops draining. Both are invisible in a log
    /// nobody is reading.
    /// </summary>
    private async Task CheckForStallOrBacklogAsync(CancellationToken ct)
    {
        try
        {
            var idleLimit = Math.Max(5, config.Notifications.StalledAfterMinutes);
            var p = SyncProgressStore.Read();
            if (p is { Status: "running" } &&
                DateTime.TryParse(p.UpdatedUtc, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var updated))
            {
                var idle = (int)(DateTime.UtcNow - updated.ToUniversalTime()).TotalMinutes;
                if (idle >= idleLimit)
                {
                    DateTime.TryParse(p.StartedUtc, null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var started);
                    await alerter.RunStalledAsync(p.Operation, started, idle, ct);
                }
            }

            var stats = queue.GetStats();
            if (stats.Failed > 0 || stats.Pending > 50)
            {
                var oldest = queue.ListByStatus("pending", 1).FirstOrDefault()?.CreatedUtc;
                await alerter.QueueNotDrainingAsync(stats.Pending, stats.Failed, oldest, ct);
            }
        }
        catch (Exception ex) { log.LogDebug("Stall/backlog check skipped ({Msg})", ex.Message); }
    }

    private bool ConsumeTrigger(string name)
    {
        try
        {
            var path = Path.Combine(AgentInfo.TriggerDir, $"{name}.trigger");
            if (!File.Exists(path)) return false;
            File.Delete(path);
            log.LogInformation("Trigger '{Name}' received", name);
            return true;
        }
        catch { return false; }
    }

    private static async Task SafeDelay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }
}
