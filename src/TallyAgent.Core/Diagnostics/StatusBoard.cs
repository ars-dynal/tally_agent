using TallyAgent.Core.Configuration;
using TallyAgent.Core.Data;
using TallyAgent.Core.Sync;

namespace TallyAgent.Core.Diagnostics;

/// <summary>One of the four boxes at the top of the Manager.
/// Tone: good | bad | warn | busy | muted.</summary>
public sealed record StatusTile(string Value, string Line1, string Line2, string Tone);

/// <summary>Everything the Manager's main screen says, as plain text.</summary>
public sealed record StatusBoard(
    string Headline, string Detail, string AlertLine, string Tone,
    StatusTile Tally, StatusTile NextSync, StatusTile LastSync, StatusTile Cloud,
    string CoverDaily, string CoverYear, string CoverYearTone, string CoverMonthEnd, string CoverWarning);

/// <summary>
/// WHAT THE MANAGER SAYS (2.6.0), worked out in one place and without a window,
/// so every sentence on the screen is covered by a test.
///
/// The screen it replaces called the agent "Healthy" from the last sync alone.
/// It could not say whether Tally was open now, when the next sync was due, or
/// how far back the agent was really reading, which is how the nightly
/// whole-year re-read stood still from 20 Nov 2026 with a green banner.
/// </summary>
public static class StatusBoardBuilder
{
    public static StatusBoard Build(AgentConfig cfg, TallyWatchSnapshot? watch, SyncProgressSnapshot? progress,
        RunRecord? last, IReadOnlyList<SyncCheckpoint> checkpoints, QueueStats? queue,
        bool? serviceRunning, DateTime now)
    {
        var n = cfg.Notifications;
        var times = SyncSchedule.ParseDailyTimes(cfg.Tally.DailySyncAt);
        DateTime? next = times.Count > 0 ? SyncSchedule.NextDailyRun(now, times) : null;
        var leads = TallyWatchPlanner.ParseThresholds(n.TallyAlertMinutesBefore) ?? [];
        var running = progress is { Status: "running" };
        var watched = n.TallyWatchEnabled && watch?.CheckedUtc is not null;
        var notReady = watched && TallyWatchPlanner.IsNotReady(watch!.Readiness);
        var retrySlot = watched ? TallyWatchPlanner.ParseSlot(watch!.RetrySlotLocal) : null;
        var minutesLeft = next is { } nx ? (nx - now).TotalMinutes : double.MaxValue;
        var atRisk = notReady && next is not null &&
                     (minutesLeft <= (leads.Count > 0 ? leads.Max() : 60) ||
                      (watch!.SlotLocal == TallyWatchPlanner.SlotKey(next.Value) && watch.AlertsSent.Count > 0));

        var tally = TallyTile(cfg, watch, running, now);
        var nextTile = NextTile(cfg, watch, times, next, retrySlot, atRisk, now);
        var lastTile = LastTile(progress, last, now);
        var cloud = CloudTile(queue);

        // ── the one sentence at the top ─────────────────────────────────
        string headline, detail, alertLine = "", tone;
        var whatToDo = notReady
            ? $"On the Tally server, {(watch!.Readiness == TallyReadiness.Closed ? "open TallyPrime and load" : "load")} " +
              $"the company{(string.IsNullOrWhiteSpace(cfg.Tally.Company) ? "" : " " + cfg.Tally.Company.Trim())}. " +
              $"The agent checks again every {TallyWatchPlanner.InWords(TimeSpan.FromMinutes(n.TallyCheckMinutes))} " +
              "and this message clears by itself."
            : "";
        var wrong = notReady ? watch!.Readiness switch
        {
            TallyReadiness.NoCompany => "No company is open in Tally.",
            TallyReadiness.WrongCompany => "The wrong company is open in Tally.",
            _ => "Tally is closed.",
        } : "";

        if (serviceRunning == false)
        {
            headline = "The agent service is stopped. Nothing syncs until it is started.";
            detail = $"Start the service “{AgentInfo.ServiceDisplayName}” in Windows Services, or restart this computer.";
            tone = "bad";
        }
        else if (running)
        {
            headline = $"Running: {Describe(progress!.Operation)}";
            detail = $"{progress.Rows:N0} records so far, {progress.DatasetsDone} of {progress.DatasetsTotal} datasets" +
                     (progress.WindowsTotal > 0 ? $", window {progress.WindowsDone} of {progress.WindowsTotal}" : "") +
                     $". Started {Past(progress.StartedUtc, now)}.";
            tone = "busy";
        }
        else if (notReady && retrySlot is { } rs)
        {
            headline = $"{wrong} The {rs:HH:mm} sync is waiting for it.";
            detail = whatToDo;
            var until = TallyWatchPlanner.ParseSlot(watch!.RetryUntilLocal);
            var nextTry = TallyWatchPlanner.ParseSlot(watch.NextRetryLocal);
            alertLine = $"The sync starts by itself as soon as Tally is ready" +
                        (nextTry is { } t ? $"; next try {t:HH:mm}" : "") +
                        (until is { } u ? $", last try by {u:HH:mm}" : "") + ".";
            tone = "bad";
        }
        else if (atRisk)
        {
            headline = $"{wrong} The {next!.Value:HH:mm} sync will not run unless this is put right.";
            detail = whatToDo;
            if (watch!.AlertTimesLocal.Count > 0)
                alertLine = $"Alert sent at {JoinAnd(watch.AlertTimesLocal)}.";
            tone = "bad";
        }
        else if (notReady)
        {
            headline = next is { } far
                ? $"{wrong} The next sync is at {TallyWatchPlanner.When(far, now)}."
                : wrong;
            detail = whatToDo;
            tone = "warn";
        }
        else if (last is null)
        {
            headline = "No sync has run yet.";
            detail = "Press “Sync now” once Tally is open and the settings are filled in.";
            tone = "warn";
        }
        else
        {
            var missing = last.DatasetsAttempted - last.DatasetsSucceeded;
            var nextText = next is { } nn ? $" The next sync is at {TallyWatchPlanner.When(nn, now)}." : "";
            switch (last.Status)
            {
                case "success":
                    headline = (watched ? "All well. Tally is open." : "All well.") + nextText;
                    detail = last.DatasetsAttempted == 0
                        ? $"Last sync {Past(last.FinishedUtc, now)}: nothing had changed in Tally, so nothing was loaded."
                        : $"Last sync {Past(last.FinishedUtc, now)}: all {last.DatasetsSucceeded} datasets, " +
                          $"{last.RecordsQueued:N0} records.";
                    tone = "good";
                    break;
                case "partial":
                    headline = $"The last sync was incomplete: {missing} of {last.DatasetsAttempted} datasets did not load.";
                    detail = $"Finished {Past(last.FinishedUtc, now)}. The Runs tab says which ones and why.{nextText}";
                    tone = "warn";
                    break;
                case "running":
                    headline = "A sync is in progress.";
                    detail = $"Started {Past(last.StartedUtc, now)}.";
                    tone = "busy";
                    break;
                case "abandoned":
                    headline = "The last sync was interrupted and did not finish.";
                    detail = $"Started {Past(last.StartedUtc, now)}. The service stopped mid-run; it resumes from where " +
                             $"it stopped and no data is lost.{nextText}";
                    tone = "warn";
                    break;
                default:
                    headline = "The last sync failed." + nextText;
                    detail = $"{Past(last.FinishedUtc ?? last.StartedUtc, now)}: " +
                             (FirstReason(last) ?? last.ErrorMessage ?? "see the Problems tab.");
                    tone = "bad";
                    break;
            }
        }

        var (year, yearTone) = CoverYear(cfg, checkpoints, now);
        return new StatusBoard(headline, detail, alertLine, tone, tally, nextTile, lastTile, cloud,
            CoverDaily(cfg, now), year, yearTone, CoverMonthEnd(cfg, checkpoints, now), NightWarning(cfg, times));
    }

    // ── tiles ───────────────────────────────────────────────────────────

    private static StatusTile TallyTile(AgentConfig cfg, TallyWatchSnapshot? w, bool running, DateTime now)
    {
        var n = cfg.Notifications;
        var every = $"every {TallyWatchPlanner.InWords(TimeSpan.FromMinutes(n.TallyCheckMinutes))}";
        if (!n.TallyWatchEnabled)
            return new("Not watched", "The Tally watch is switched off in the settings.", "", "muted");
        if (w?.CheckedUtc is null)
            return new("Not checked yet", $"The service looks at Tally {every}.", "", "muted");

        var checkedAt = ParseUtc(w.CheckedUtc);
        var stale = !running && checkedAt is { } c &&
                    (now - c).TotalMinutes > Math.Max(20, n.TallyCheckMinutes * 3);
        var line2 = stale
            ? $"Last checked {Past(w.CheckedUtc, now)}. The service is not reporting."
            : $"Checked {Clock(w.CheckedUtc, now)}, {every}";
        var since = w.NotReadySinceUtc is null ? "" : $" since {Clock(w.NotReadySinceUtc, now)}";
        return w.Readiness switch
        {
            TallyReadiness.Ready => new("Open",
                w.CompanyChecked && w.Companies.Count > 0
                    ? PickCompany(w.Companies, cfg.Tally.Company)
                    : "Answering. The company is checked before each sync.",
                line2, stale ? "warn" : "good"),
            TallyReadiness.Closed => new("Closed", $"Not answering{since}", line2, "bad"),
            TallyReadiness.NoCompany => new("No company open", $"Tally is open, no company loaded{since}", line2, "bad"),
            TallyReadiness.WrongCompany => new("Wrong company open",
                w.Companies.Count > 0 ? $"Open: {string.Join(", ", w.Companies)}" : $"Not the configured company{since}",
                line2, "bad"),
            _ => new("Not known", "Tally has not given a clear answer yet.", line2, "muted"),
        };
    }

    private static string PickCompany(IReadOnlyList<string> open, string configured) =>
        open.FirstOrDefault(c => c.Equals(configured?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? open[0];

    private static StatusTile NextTile(AgentConfig cfg, TallyWatchSnapshot? w, List<TimeOnly> times,
        DateTime? next, DateTime? retrySlot, bool atRisk, DateTime now)
    {
        var s = cfg.Tally;
        var n = cfg.Notifications;
        if (next is not { } slot)
            return new($"Every {TallyWatchPlanner.InWords(TimeSpan.FromMinutes(s.SyncFrequencyMinutes))}",
                "No fixed times are set.", "", "muted");

        bool Night(DateTime t) => MonthEndPlanner.InWindow(t.Hour, s.MonthEndHourLocal, s.MonthEndLatestHourLocal)
                                  && (s.FullYearRefreshEnabled || s.MonthEndSnapshotEnabled);
        var after = SyncSchedule.NextDailyRun(slot, times);
        var then = $"Then {TallyWatchPlanner.When(after, now)}{(Night(after) ? " with the night steps" : "")}";

        if (retrySlot is { } rs)
        {
            var nextTry = TallyWatchPlanner.ParseSlot(w?.NextRetryLocal);
            var until = TallyWatchPlanner.ParseSlot(w?.RetryUntilLocal);
            return new($"{rs:HH:mm}, waiting for Tally",
                (nextTry is { } t ? $"Next try {t:HH:mm}" : "Trying again shortly") +
                (until is { } u ? $", last try by {u:HH:mm}" : ""),
                $"Then {TallyWatchPlanner.When(slot, now)}", "bad");
        }

        var inWords = $"In {TallyWatchPlanner.InWords(slot - now)}{(Night(slot) ? ", with the night steps" : "")}";
        if (atRisk)
            return new($"{TallyWatchPlanner.When(slot, now)}, at risk", inWords,
                n.MissedSyncRetryWindowMinutes > 0
                    ? $"If still not ready: retry every {TallyWatchPlanner.InWords(TimeSpan.FromMinutes(n.MissedSyncRetryMinutes))} " +
                      $"until {slot.AddMinutes(n.MissedSyncRetryWindowMinutes):HH:mm}"
                    : "If still not ready at that time, the sync is missed",
                "bad");
        return new(TallyWatchPlanner.When(slot, now), inWords, then, "good");
    }

    private static StatusTile LastTile(SyncProgressSnapshot? p, RunRecord? last, DateTime now)
    {
        if (p is { Status: "running" })
            return new("Running", $"Started {Past(p.StartedUtc, now)}", $"{p.Rows:N0} records so far", "busy");
        if (last is null) return new("None yet", "No sync has run on this computer.", "", "muted");

        var took = last.Duration is { } d ? $", took {Math.Max(1, (int)Math.Round(d.TotalMinutes))} min" : "";
        var days = DateOnly.TryParse(last.WindowFrom, out var f) && DateOnly.TryParse(last.WindowTo, out var t)
            ? $", {t.DayNumber - f.DayNumber + 1} days" : "";
        var missing = last.DatasetsAttempted - last.DatasetsSucceeded;
        return last.Status switch
        {
            "success" => new("Completed", Sentence(Past(last.FinishedUtc, now)) + took,
                last.DatasetsAttempted == 0 ? "Nothing had changed in Tally" : $"{last.RecordsQueued:N0} records{days}", "good"),
            "partial" => new("Incomplete", Sentence(Past(last.FinishedUtc, now)) + took,
                $"{missing} of {last.DatasetsAttempted} datasets did not load", "warn"),
            "running" => new("Running", $"Started {Past(last.StartedUtc, now)}", "", "busy"),
            "abandoned" => new("Interrupted", $"Started {Past(last.StartedUtc, now)}", "Resumes from where it stopped", "warn"),
            _ => new("Failed", Sentence(Past(last.FinishedUtc ?? last.StartedUtc, now)),
                Shorten(FirstReason(last) ?? last.ErrorMessage ?? "See the Problems tab", 90), "bad"),
        };
    }

    private static StatusTile CloudTile(QueueStats? q)
    {
        if (q is null || q.Pending < 0) return new("Not known", "The upload queue could not be read.", "", "muted");
        var line1 = $"{q.Pending:N0} waiting to send";
        var line2 = $"{q.Failed:N0} stuck";
        if (q.Failed > 0) return new("Uploads stuck", line1, line2 + ": use More, Retry failed uploads", "bad");
        if (q.Pending > 0) return new("Sending", line1, line2, "busy");
        return new("Up to date", line1, line2, "good");
    }

    // ── how far back the agent reads ────────────────────────────────────

    private static string CoverDaily(AgentConfig cfg, DateTime now)
    {
        var s = cfg.Tally;
        var from = now.Date.AddDays(-s.IncrementalLookbackDays);
        var text = s.IncrementalLookbackDays == 1
            ? $"Yesterday and today, from {from:d MMM}"
            : $"Last {s.IncrementalLookbackDays} days, from {from:d MMM}";
        if (s.CoverPreviousMonthUntilDay > 0 && now.Day <= s.CoverPreviousMonthUntilDay)
            text += $"; and the whole of {now.AddMonths(-1):MMMM} until the {Ordinal(s.CoverPreviousMonthUntilDay)}";
        return text;
    }

    private static (string Text, string Tone) CoverYear(AgentConfig cfg, IReadOnlyList<SyncCheckpoint> cps, DateTime now)
    {
        var s = cfg.Tally;
        if (!s.FullYearRefreshEnabled || !s.EnableVouchers) return ("Switched off", "warn");
        var complete = cps.FirstOrDefault(c => c.Dataset == SyncEngine.FullYearRefreshComplete);
        var frontier = cps.FirstOrDefault(c => c.Dataset == SyncEngine.FullYearRefreshFrontier);
        var progress = frontier is { FullSyncDone: false } && DateOnly.TryParse(frontier.LastToDate, out var upTo)
            ? $"; the pass in progress has reached {upTo:d MMM}" : "";

        if (complete is not null && DateOnly.TryParse(complete.LastFromDate, out var from)
                                 && DateOnly.TryParse(complete.LastToDate, out var to))
        {
            var when = ParseUtc(complete.LastSuccessUtc);
            var late = when is { } w && (now - w).TotalHours > 36;
            return ($"{from:d MMM} to {to:d MMM}, complete {Past(complete.LastSuccessUtc, now)}{progress}" +
                    (late ? ". No complete pass since." : ""), late ? "warn" : "good");
        }
        if (frontier is { FullSyncDone: false })
            return ($"First pass in progress{progress}", "busy");
        return ("No complete pass yet with this version. The first runs after the next night sync.", "warn");
    }

    private static string CoverMonthEnd(AgentConfig cfg, IReadOnlyList<SyncCheckpoint> cps, DateTime now)
    {
        if (!cfg.Tally.MonthEndSnapshotEnabled) return "Switched off";
        var months = cps.Where(c => c.Dataset.StartsWith(SyncEngine.MonthEndCheckpointPrefix, StringComparison.Ordinal))
            .Select(c => (Ok: DateOnly.TryParse(c.Dataset[SyncEngine.MonthEndCheckpointPrefix.Length..], out var d),
                          Month: d, c.LastSuccessUtc))
            .Where(x => x.Ok).OrderBy(x => x.Month).ToList();
        if (months.Count == 0) return "None yet";
        var lastRead = months.Select(m => m.LastSuccessUtc).Where(u => u is not null).Max();
        var first = months[0].Month;
        var final = months[^1].Month;
        var range = first == final ? $"{first:MMM yyyy}"
            : first.Year == final.Year ? $"{first:MMM} to {final:MMM yyyy}" : $"{first:MMM yyyy} to {final:MMM yyyy}";
        return $"{range}, last read {Past(lastRead, now)}";
    }

    /// <summary>The trap in 2.5.x: the whole-year re-read and the month-end
    /// reports run only after a sync that starts inside the night window. A
    /// schedule with no time in that window never ran them, and nothing said so.</summary>
    public static string NightWarning(AgentConfig cfg, IReadOnlyList<TimeOnly> times)
    {
        var s = cfg.Tally;
        if (times.Count == 0 || !(s.FullYearRefreshEnabled || s.MonthEndSnapshotEnabled)) return "";
        if (times.Any(t => MonthEndPlanner.InWindow(t.Hour, s.MonthEndHourLocal, s.MonthEndLatestHourLocal))) return "";
        return $"No sync is scheduled between {s.MonthEndHourLocal:00}:00 and {s.MonthEndLatestHourLocal:00}:00, so the " +
               "whole-year re-read and the month-end reports never run. Add a time in that range in Settings.";
    }

    // ── wording helpers ─────────────────────────────────────────────────

    /// <summary>"extract:ledgers" is not a sentence.</summary>
    public static string Describe(string operation)
    {
        if (operation.StartsWith("extract:vouchers", StringComparison.OrdinalIgnoreCase))
            return "reading vouchers from Tally " + operation[(operation.IndexOf(' ') + 1)..];
        if (operation.StartsWith("extract:", StringComparison.OrdinalIgnoreCase))
            return "reading " + operation["extract:".Length..].Replace('_', ' ') + " from Tally";
        if (operation.StartsWith("full-year refresh", StringComparison.OrdinalIgnoreCase))
            return "re-reading the year, " + operation["full-year refresh".Length..].Trim().Replace("..", " to ");
        return operation switch
        {
            "preflight" => "checking Tally is reachable",
            "idle" => "idle",
            _ => operation,
        };
    }

    private static string? FirstReason(RunRecord r) =>
        r.Failures().Count > 0 ? $"{r.Failures()[0].Dataset}: {r.Failures()[0].Reason}" : null;

    private static DateTime? ParseUtc(string? utc) =>
        DateTime.TryParse(utc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
            ? t.ToLocalTime() : null;

    /// <summary>"15:00" today, otherwise "27 Dec 21:44".</summary>
    private static string Clock(string? utc, DateTime now) =>
        ParseUtc(utc) is { } t ? (t.Date == now.Date ? $"{t:HH:mm}" : $"{t:d MMM HH:mm}") : "unknown";

    /// <summary>"today 15:00", "yesterday 21:44", "24 Dec 21:44".</summary>
    public static string Past(string? utc, DateTime now)
    {
        if (ParseUtc(utc) is not { } t) return "at an unknown time";
        if (t.Date == now.Date) return $"today {t:HH:mm}";
        if (t.Date == now.Date.AddDays(-1)) return $"yesterday {t:HH:mm}";
        return $"{t:d MMM HH:mm}";
    }

    private static string Sentence(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    private static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    private static string Ordinal(int day) => day + ((day % 100) is 11 or 12 or 13 ? "th" : (day % 10) switch
    {
        1 => "st", 2 => "nd", 3 => "rd", _ => "th",
    });
}
