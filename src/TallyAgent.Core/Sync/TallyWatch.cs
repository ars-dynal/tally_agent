using System.Text.Json;
using System.Text.Json.Serialization;
using TallyAgent.Core.Notifications;

namespace TallyAgent.Core.Sync;

/// <summary>What the Tally watch last saw.</summary>
public enum TallyReadiness
{
    /// <summary>Tally answers (and, when it was asked, the company is open).</summary>
    Ready,
    /// <summary>Nothing answers on Tally's port.</summary>
    Closed,
    /// <summary>Tally is open but no company is loaded.</summary>
    NoCompany,
    /// <summary>Tally is open with a company other than the configured one.</summary>
    WrongCompany,
    /// <summary>Tally answered in a way that says nothing about open or closed
    /// (busy, timed out). Never alerted on.</summary>
    Unknown,
}

/// <summary>
/// TALLY WATCH (2.6.0): what the service knows about Tally between syncs, and
/// which "Tally is closed" alerts it has already sent. The service writes it to
/// ProgramData so the Manager (a separate process) can show the present state,
/// and so a service restart does not send the same alert twice.
/// </summary>
public sealed class TallyWatchSnapshot
{
    /// <summary>ready | closed | no_company | wrong_company | unknown</summary>
    [JsonPropertyName("state")] public string State { get; set; } = "unknown";
    /// <summary>True when the company was verified at the last look; false when
    /// only the port was tested (the routine look between syncs).</summary>
    [JsonPropertyName("companyChecked")] public bool CompanyChecked { get; set; }
    [JsonPropertyName("companies")] public List<string> Companies { get; set; } = [];
    [JsonPropertyName("checkedUtc")] public string? CheckedUtc { get; set; }
    [JsonPropertyName("notReadySinceUtc")] public string? NotReadySinceUtc { get; set; }
    [JsonPropertyName("lastReadyUtc")] public string? LastReadyUtc { get; set; }

    /// <summary>The scheduled sync the alert bookkeeping below belongs to (local, "yyyy-MM-dd HH:mm").</summary>
    [JsonPropertyName("slotLocal")] public string? SlotLocal { get; set; }
    /// <summary>Lead times (minutes before the sync) already alerted for that sync.</summary>
    [JsonPropertyName("alertsSent")] public List<int> AlertsSent { get; set; } = [];
    /// <summary>Local times ("HH:mm") those alerts went out, for the Manager.</summary>
    [JsonPropertyName("alertTimesLocal")] public List<string> AlertTimesLocal { get; set; } = [];
    /// <summary>"Tally is back" has been sent for that sync.</summary>
    [JsonPropertyName("backSent")] public bool BackSent { get; set; }

    /// <summary>A scheduled sync that found Tally closed and is being retried (local, "yyyy-MM-dd HH:mm").</summary>
    [JsonPropertyName("retrySlotLocal")] public string? RetrySlotLocal { get; set; }
    [JsonPropertyName("retryUntilLocal")] public string? RetryUntilLocal { get; set; }
    [JsonPropertyName("nextRetryLocal")] public string? NextRetryLocal { get; set; }
    /// <summary>The last scheduled sync that was given up on.</summary>
    [JsonPropertyName("lastMissedSlotLocal")] public string? LastMissedSlotLocal { get; set; }
    /// <summary>Tally has not been seen ready since a sync was missed. While this
    /// is true later syncs get no "at risk" alerts (one "missed" mail each
    /// instead), so a Tally left closed over a holiday is not a mail every half hour.</summary>
    [JsonPropertyName("quietSinceMiss")] public bool QuietSinceMiss { get; set; }

    [JsonPropertyName("updatedUtc")] public string? UpdatedUtc { get; set; }

    [JsonIgnore]
    public TallyReadiness Readiness => State switch
    {
        "ready" => TallyReadiness.Ready,
        "closed" => TallyReadiness.Closed,
        "no_company" => TallyReadiness.NoCompany,
        "wrong_company" => TallyReadiness.WrongCompany,
        _ => TallyReadiness.Unknown,
    };

    public TallyWatchSnapshot Clone() => new()
    {
        State = State, CompanyChecked = CompanyChecked, Companies = [.. Companies],
        CheckedUtc = CheckedUtc, NotReadySinceUtc = NotReadySinceUtc, LastReadyUtc = LastReadyUtc,
        SlotLocal = SlotLocal, AlertsSent = [.. AlertsSent], AlertTimesLocal = [.. AlertTimesLocal],
        BackSent = BackSent, RetrySlotLocal = RetrySlotLocal, RetryUntilLocal = RetryUntilLocal,
        NextRetryLocal = NextRetryLocal, LastMissedSlotLocal = LastMissedSlotLocal,
        QuietSinceMiss = QuietSinceMiss, UpdatedUtc = UpdatedUtc,
    };
}

/// <summary>Reads and writes the watch snapshot at
/// C:\ProgramData\TallyBigQueryAgent\tally-watch.json. Best effort, like the
/// progress file: a failed write never affects a sync or an alert.</summary>
public static class TallyWatchStore
{
    public static string FilePath => Path.Combine(AgentInfo.DataDir, "tally-watch.json");

    private static readonly object Gate = new();

    public static void Write(TallyWatchSnapshot snapshot, string? path = null)
    {
        try
        {
            snapshot.UpdatedUtc = DateTime.UtcNow.ToString("O");
            lock (Gate)
            {
                var final = path ?? FilePath;
                var tmp = final + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
                File.Move(tmp, final, overwrite: true);
            }
        }
        catch
        {
            // ignored on purpose
        }
    }

    public static TallyWatchSnapshot? Read(string? path = null)
    {
        try
        {
            var final = path ?? FilePath;
            if (!File.Exists(final)) return null;
            return JsonSerializer.Deserialize<TallyWatchSnapshot>(File.ReadAllText(final));
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>The one copy of the watch snapshot inside the service. The watch
/// worker and the sync worker both change it; every change is written to disk.</summary>
public sealed class TallyWatchState
{
    private readonly object _gate = new();
    private readonly string? _path;
    private TallyWatchSnapshot _snapshot;
    private int _retryNow;

    /// <param name="path">Test override for the file; null = ProgramData.</param>
    /// <param name="load">False starts empty instead of reading the file.</param>
    public TallyWatchState(string? path = null, bool load = true)
    {
        _path = path;
        _snapshot = (load ? TallyWatchStore.Read(path) : null) ?? new TallyWatchSnapshot();
    }

    public TallyWatchSnapshot Current
    {
        get { lock (_gate) return _snapshot.Clone(); }
    }

    public TallyWatchSnapshot Update(Action<TallyWatchSnapshot> change)
    {
        lock (_gate)
        {
            change(_snapshot);
            TallyWatchStore.Write(_snapshot, _path);
            return _snapshot.Clone();
        }
    }

    /// <summary>The watch saw Tally come back while a missed sync is being
    /// retried: ask the sync worker to try now instead of at its next retry.</summary>
    public void RequestRetryNow() => Interlocked.Exchange(ref _retryNow, 1);

    public bool ConsumeRetryNow() => Interlocked.Exchange(ref _retryNow, 0) == 1;
}

/// <summary>What to do after a scheduled sync found Tally closed.</summary>
public sealed record MissedSyncDecision(bool Retry, DateTime RetryAtLocal, DateTime RetryUntilLocal);

/// <summary>A ready-to-send alert.</summary>
public sealed record WatchMessage(string Title, string Body);

/// <summary>
/// The decisions of the Tally watch, as pure functions of the clock, so they are
/// tested without Tally, without a service and without waiting.
/// </summary>
public static class TallyWatchPlanner
{
    public const string SlotFormat = "yyyy-MM-dd HH:mm";

    public static string SlotKey(DateTime slotLocal) =>
        slotLocal.ToString(SlotFormat, System.Globalization.CultureInfo.InvariantCulture);

    public static DateTime? ParseSlot(string? value) =>
        DateTime.TryParseExact(value, SlotFormat, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t : null;

    /// <summary>"60,30" → [60, 30], largest first. Blank → none (no early alerts).
    /// Null when any entry is not a whole number of minutes between 1 and 720.</summary>
    public static List<int>? ParseThresholds(string? value)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(value)) return list;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var m) || m is < 1 or > 720) return null;
            if (!list.Contains(m)) list.Add(m);
        }
        list.Sort((a, b) => b.CompareTo(a));
        return list;
    }

    /// <summary>What a probe result says about Tally. Only the four "Tally is
    /// not usable" answers count as not ready; a busy or slow Tally is open.</summary>
    public static TallyReadiness Classify(bool ok, ErrorCategory? category) =>
        ok ? TallyReadiness.Ready : category switch
        {
            ErrorCategory.TallyNotRunning or ErrorCategory.TallyPortUnavailable => TallyReadiness.Closed,
            ErrorCategory.TallyCompanyNotOpen => TallyReadiness.NoCompany,
            ErrorCategory.TallyCompanyMismatch => TallyReadiness.WrongCompany,
            null => TallyReadiness.Closed,
            _ => TallyReadiness.Unknown,
        };

    public static bool IsNotReady(TallyReadiness r) =>
        r is TallyReadiness.Closed or TallyReadiness.NoCompany or TallyReadiness.WrongCompany;

    public static string StateName(TallyReadiness r) => r switch
    {
        TallyReadiness.Ready => "ready",
        TallyReadiness.Closed => "closed",
        TallyReadiness.NoCompany => "no_company",
        TallyReadiness.WrongCompany => "wrong_company",
        _ => "unknown",
    };

    /// <summary>
    /// The lead time to alert for NOW, or null. An alert is due when the sync is
    /// still ahead, at least one lead time has been reached, and the nearest
    /// reached one has not been sent. A service that starts 20 minutes before a
    /// sync therefore sends ONE alert (for 30), not two.
    /// </summary>
    public static int? AlertDue(DateTime nowLocal, DateTime slotLocal,
        IReadOnlyList<int> thresholds, IReadOnlyCollection<int> sent)
    {
        var minutesLeft = (slotLocal - nowLocal).TotalMinutes;
        if (minutesLeft <= 0) return null;
        var reached = thresholds.Where(t => minutesLeft <= t).ToList();
        if (reached.Count == 0) return null;
        var nearest = reached.Min();
        return sent.Contains(nearest) ? null : nearest;
    }

    /// <summary>Every lead time already reached at this moment (all are marked
    /// sent when one alert goes out).</summary>
    public static List<int> Reached(DateTime nowLocal, DateTime slotLocal, IReadOnlyList<int> thresholds)
    {
        var minutesLeft = (slotLocal - nowLocal).TotalMinutes;
        return minutesLeft <= 0 ? [] : thresholds.Where(t => minutesLeft <= t).ToList();
    }

    /// <summary>
    /// A scheduled sync found Tally closed. Try again in <paramref name="retryEveryMinutes"/>,
    /// as long as that is still inside the retry period and before the next
    /// scheduled sync (which then takes over). Otherwise give the sync up.
    /// </summary>
    public static MissedSyncDecision AfterMiss(DateTime nowLocal, DateTime slotLocal, DateTime nextSlotLocal,
        int retryEveryMinutes, int retryWindowMinutes)
    {
        var until = slotLocal.AddMinutes(Math.Max(0, retryWindowMinutes));
        var retryAt = nowLocal.AddMinutes(Math.Max(1, retryEveryMinutes));
        var retry = retryWindowMinutes > 0 && retryAt <= until && retryAt < nextSlotLocal;
        return new MissedSyncDecision(retry, retryAt, until);
    }

    /// <summary>What one look at Tally leads to: at most one alert to send, and
    /// whether to wake a sync that is waiting to retry.</summary>
    public sealed record WatchOutcome(WatchMessage? Closed, WatchMessage? Back, string Key, bool RetryNow)
    {
        public static readonly WatchOutcome Nothing = new(null, null, "", false);
    }

    /// <summary>The key that makes each alert its own conversation, so neither the
    /// agent's cooldown nor the cloud's once-a-day throttle swallows the second
    /// alert of an evening: the sync it is about, what it says, and when it was sent.</summary>
    public static string AlertKey(DateTime slotLocal, string suffix) =>
        $"sync {slotLocal.ToString("dd-MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture)}" +
        (suffix.Length == 0 ? "" : $" ({suffix})");

    /// <summary>
    /// ONE LOOK AT TALLY. Records what was seen in <paramref name="s"/> and decides
    /// what, if anything, to tell people. Everything the Tally watch does between
    /// syncs goes through here.
    ///
    ///   not ready, a sync is near, lead time reached, not yet alerted → "at risk" alert
    ///   ready again after an alert                                    → "Tally is back", once
    ///   ready again while a missed sync is being retried              → wake the sync
    ///
    /// <paramref name="companyChecked"/> is false for the routine look, which
    /// only tests the port; "Tally is back" is never sent on a port test alone.
    /// </summary>
    public static WatchOutcome Observe(TallyWatchSnapshot s, TallyReadiness readiness, bool companyChecked,
        IReadOnlyList<string> companies, DateTime nowLocal, DateTime? nextSlotLocal,
        IReadOnlyList<int> thresholds, string machine, string company,
        int retryEveryMinutes, int retryWindowMinutes)
    {
        var nowUtc = nowLocal.ToUniversalTime().ToString("O");
        s.CheckedUtc = nowUtc;
        if (readiness == TallyReadiness.Unknown) return WatchOutcome.Nothing;   // busy is not closed

        var wasNotReady = IsNotReady(s.Readiness);
        var wasQuiet = s.QuietSinceMiss;
        var notReady = IsNotReady(readiness);
        s.State = StateName(readiness);
        s.CompanyChecked = companyChecked;
        s.Companies = [.. companies];
        if (notReady)
        {
            if (!wasNotReady || s.NotReadySinceUtc is null) s.NotReadySinceUtc = nowUtc;
        }
        else
        {
            s.NotReadySinceUtc = null;
            s.LastReadyUtc = nowUtc;
            if (companyChecked) s.QuietSinceMiss = false;
        }

        // A missed sync is being retried: the sync worker owns that conversation.
        if (s.RetrySlotLocal is not null)
            return WatchOutcome.Nothing with { RetryNow = !notReady && companyChecked };

        if (nextSlotLocal is not { } slot) return WatchOutcome.Nothing;
        var key = SlotKey(slot);
        if (s.SlotLocal != key)
        {
            // The sync the alerts were about has passed. If nobody has been told
            // that Tally is back, say so now rather than never.
            var owed = !notReady && companyChecked && ((s.AlertsSent.Count > 0 && !s.BackSent) || wasQuiet);
            s.SlotLocal = key;
            s.AlertsSent.Clear();
            s.AlertTimesLocal.Clear();
            s.BackSent = false;
            if (owed)
                return new WatchOutcome(null, BackLaterMessage(machine, nowLocal, slot), AlertKey(slot, $"back {nowLocal:HH:mm}"), false);
        }
        else if (!notReady && companyChecked && wasQuiet)
        {
            return new WatchOutcome(null, BackLaterMessage(machine, nowLocal, slot), AlertKey(slot, $"back {nowLocal:HH:mm}"), false);
        }

        if (notReady)
        {
            if (s.BackSent)
            {
                // Closed AGAIN after "Tally is back": the nearest lead time may alert once more.
                var again = Reached(nowLocal, slot, thresholds);
                if (again.Count > 0) s.AlertsSent.Remove(again.Min());
                s.BackSent = false;
            }
            if (s.QuietSinceMiss) return WatchOutcome.Nothing;
            if (AlertDue(nowLocal, slot, thresholds, s.AlertsSent) is not { } due) return WatchOutcome.Nothing;
            foreach (var r in Reached(nowLocal, slot, thresholds))
                if (!s.AlertsSent.Contains(r)) s.AlertsSent.Add(r);
            s.AlertTimesLocal.Add(nowLocal.ToString("HH:mm"));
            DateTime? since = DateTime.TryParse(s.NotReadySinceUtc, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime() : null;
            return new WatchOutcome(
                ClosedMessage(readiness, machine, company, nowLocal, slot, since, retryEveryMinutes, retryWindowMinutes),
                null, AlertKey(slot, $"{due} min before, {nowLocal:HH:mm}"), false);
        }

        if (companyChecked && s.AlertsSent.Count > 0 && !s.BackSent)
        {
            s.BackSent = true;
            return new WatchOutcome(null, BackMessage(machine, nowLocal, slot, startingNow: false),
                AlertKey(slot, $"back {nowLocal:HH:mm}"), false);
        }
        return WatchOutcome.Nothing;
    }

    /// <summary>Does the next look need the company verified (a real, small
    /// request to Tally), or is a port test enough? The company is asked for
    /// only when the answer changes what people are told.</summary>
    public static bool NeedsCompanyCheck(TallyWatchSnapshot s, DateTime nowLocal, DateTime? nextSlotLocal,
        IReadOnlyList<int> thresholds, int checkMinutes)
    {
        if (s.RetrySlotLocal is not null || s.QuietSinceMiss || s.AlertsSent.Count > 0) return true;
        if (IsNotReady(s.Readiness)) return true;
        if (nextSlotLocal is not { } slot || thresholds.Count == 0) return false;
        var minutesLeft = (slot - nowLocal).TotalMinutes;
        return minutesLeft > 0 && minutesLeft <= thresholds.Max() + Math.Max(1, checkMinutes);
    }

    // ── wording ────────────────────────────────────────────────────────

    /// <summary>"58 minutes", "1 hour", "1 h 5 min".</summary>
    public static string InWords(TimeSpan span)
    {
        var minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
        if (minutes < 60) return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        var h = minutes / 60;
        var m = minutes % 60;
        if (m == 0) return h == 1 ? "1 hour" : $"{h} hours";
        return $"{h} h {m} min";
    }

    /// <summary>"19:00 today", "08:30 tomorrow", "19:00 on 31 Dec".</summary>
    public static string When(DateTime slotLocal, DateTime nowLocal)
    {
        var time = slotLocal.ToString("HH:mm");
        if (slotLocal.Date == nowLocal.Date) return $"{time} today";
        if (slotLocal.Date == nowLocal.Date.AddDays(1)) return $"{time} tomorrow";
        return $"{time} on {slotLocal:dd MMM}";
    }

    private static string WhatIsWrong(TallyReadiness r) => r switch
    {
        TallyReadiness.NoCompany => "Tally is open but no company is loaded",
        TallyReadiness.WrongCompany => "Tally is open with a different company",
        _ => "Tally is closed",
    };

    private static string LoadCompany(string company) =>
        string.IsNullOrWhiteSpace(company)
            ? "open TallyPrime and load the company"
            : $"open TallyPrime and load the company {company.Trim()}";

    /// <summary>The alert sent BEFORE a scheduled sync when Tally is not ready.</summary>
    public static WatchMessage ClosedMessage(TallyReadiness readiness, string machine, string company,
        DateTime nowLocal, DateTime slotLocal, DateTime? notReadySinceLocal,
        int retryEveryMinutes, int retryWindowMinutes)
    {
        var slot = slotLocal.ToString("HH:mm");
        var title = readiness switch
        {
            TallyReadiness.NoCompany => $"No company is open in Tally: the {slot} sync is at risk",
            TallyReadiness.WrongCompany => $"The wrong company is open in Tally: the {slot} sync is at risk",
            _ => $"Tally is closed: the {slot} sync is at risk",
        };
        var since = notReadySinceLocal is { } s
            ? (s.Date == nowLocal.Date ? $" since {s:HH:mm}" : $" since {s:dd MMM HH:mm}")
            : "";
        var retry = retryWindowMinutes > 0
            ? $"If it is still not ready at {slot}, the agent tries again every " +
              $"{InWords(TimeSpan.FromMinutes(retryEveryMinutes))} until " +
              $"{slotLocal.AddMinutes(retryWindowMinutes):HH:mm}, then sends one mail saying the sync was missed."
            : $"If it is still not ready at {slot}, the sync is missed.";
        var body =
            $"{WhatIsWrong(readiness)} on {machine}{since} (checked {nowLocal:HH:mm}).\n" +
            $"The next sync is scheduled for {When(slotLocal, nowLocal)}, in {InWords(slotLocal - nowLocal)}. " +
            "It cannot run until this is put right.\n" +
            $"What to do: on the Tally server, {LoadCompany(company)}. Nothing else is needed.\n" +
            retry + "\n" +
            "You will get one short mail when Tally is ready again.";
        return new WatchMessage(title, body);
    }

    /// <summary>Sent once when Tally is ready again after an alert, before the sync.</summary>
    public static WatchMessage BackMessage(string machine, DateTime nowLocal, DateTime slotLocal, bool startingNow)
    {
        var slot = slotLocal.ToString("HH:mm");
        return startingNow
            ? new WatchMessage($"Tally is back: the {slot} sync is starting now",
                $"Tally is open again on {machine} with the company loaded (checked {nowLocal:HH:mm}).\n" +
                $"The sync that was due at {slot} is starting now, late. Nothing needs to be done.")
            : new WatchMessage($"Tally is back: the {slot} sync will run",
                $"Tally is open again on {machine} with the company loaded (checked {nowLocal:HH:mm}).\n" +
                $"The {When(slotLocal, nowLocal)} sync will run as planned. Nothing needs to be done.");
    }

    /// <summary>Sent once when Tally is ready again after the sync it was warned
    /// about has already passed (run or missed).</summary>
    public static WatchMessage BackLaterMessage(string machine, DateTime nowLocal, DateTime nextSlotLocal) =>
        new($"Tally is back: the next sync is at {When(nextSlotLocal, nowLocal)}",
            $"Tally is open again on {machine} with the company loaded (checked {nowLocal:HH:mm}).\n" +
            $"The next sync is at {When(nextSlotLocal, nowLocal)}. To bring the cloud up to date sooner, " +
            "press Sync now in the agent.");

    /// <summary>Sent once when a scheduled sync is given up on.</summary>
    public static WatchMessage MissedMessage(TallyReadiness readiness, string machine, string company,
        DateTime nowLocal, DateTime slotLocal, DateTime nextSlotLocal)
    {
        var slot = slotLocal.ToString("HH:mm");
        var title = readiness switch
        {
            TallyReadiness.NoCompany => $"The {slot} sync was missed: no company was open in Tally",
            TallyReadiness.WrongCompany => $"The {slot} sync was missed: the wrong company was open in Tally",
            _ => $"The {slot} sync was missed: Tally stayed closed",
        };
        var body =
            $"{WhatIsWrong(readiness)} on {machine}, and has been from {slot} to {nowLocal:HH:mm}, " +
            $"so the {slot} sync did not run.\n" +
            $"The next sync is at {When(nextSlotLocal, nowLocal)}. Entries made in Tally since the last " +
            "good sync are not in the cloud until a sync runs.\n" +
            $"What to do: on the Tally server, {LoadCompany(company)}. Then press Sync now in the " +
            "agent, or leave it to the next scheduled sync.";
        return new WatchMessage(title, body);
    }
}
