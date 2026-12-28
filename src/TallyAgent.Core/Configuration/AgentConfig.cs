using System.Text.Json.Serialization;

namespace TallyAgent.Core.Configuration;

/// <summary>Root configuration model persisted at C:\ProgramData\TallyBigQueryAgent\config.json.
/// Secret-valued fields are stored DPAPI-encrypted ("dpapi:...") — use ConfigStore to
/// read decrypted values; never serialize decrypted secrets back to disk.</summary>
public sealed class AgentConfig
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = AgentInfo.SchemaVersion;
    [JsonPropertyName("tally")] public TallySettings Tally { get; set; } = new();
    [JsonPropertyName("cloud")] public CloudSettings Cloud { get; set; } = new();
    [JsonPropertyName("notifications")] public NotificationSettings Notifications { get; set; } = new();
    [JsonPropertyName("advanced")] public AdvancedSettings Advanced { get; set; } = new();
}

public sealed class TallySettings
{
    [JsonPropertyName("host")] public string Host { get; set; } = "127.0.0.1";
    [JsonPropertyName("port")] public int Port { get; set; } = 9000;
    [JsonPropertyName("company")] public string Company { get; set; } = "";
    /// <summary>ISO date (yyyy-MM-dd) from which historical vouchers are extracted.</summary>
    [JsonPropertyName("extractionStartDate")] public string ExtractionStartDate { get; set; } = "";
    /// <summary>Optional ISO date (yyyy-MM-dd) at which the historical backfill
    /// STOPS. Set it together with extractionStartDate to walk exactly one
    /// financial year at a time (e.g. 2019-04-01 to 2020-03-31), so the range
    /// Tally is asked for is bounded by that year instead of the whole history.
    /// Blank (the default) means walk to today, which is what the machine
    /// tracking live data should use.</summary>
    [JsonPropertyName("extractionEndDate")] public string ExtractionEndDate { get; set; } = "";
    [JsonPropertyName("syncFrequencyMinutes")] public int SyncFrequencyMinutes { get; set; } = 15;
    /// <summary>ONE SYNC A DAY, AT THIS LOCAL TIME (HH:mm), e.g. "21:00" -- after the
    /// working day, so the books are read once when they are complete rather than
    /// polled every hour while accounts is still posting. When set, the interval in
    /// syncFrequencyMinutes is ignored for scheduled runs; "Sync now" still runs at
    /// once. Blank keeps the interval schedule. Read at service start.</summary>
    [JsonPropertyName("dailySyncAt")] public string DailySyncAt { get; set; } = "";
    [JsonPropertyName("requestTimeoutSeconds")] public int RequestTimeoutSeconds { get; set; } = 120;
    /// <summary>Timeout for windowed voucher extraction requests, which are the
    /// heaviest calls the agent makes. Defaults higher than requestTimeoutSeconds
    /// so a large month gets a fair chance before the window is split.</summary>
    [JsonPropertyName("voucherTimeoutSeconds")] public int VoucherTimeoutSeconds { get; set; } = 180;
    /// <summary>Timeout for full-financial-year snapshot reports (Trial Balance,
    /// Balance Sheet, P&amp;L, Stock Summary). These are never retried at the
    /// same size inside a cycle — a timeout simply defers the snapshot to the
    /// next snapshot slot.</summary>
    [JsonPropertyName("snapshotTimeoutSeconds")] public int SnapshotTimeoutSeconds { get; set; } = 300;
    /// <summary>Server-local hour (0-23) after which the once-daily snapshot
    /// reports (TB/BS/P&amp;L/Stock Summary/outstanding) are extracted. They are
    /// the heaviest thing the agent asks Tally for, so they run once per day
    /// (default 20:00 — after office hours), on the first ever run, and on a
    /// Force Full Sync. Set snapshotEveryCycle=true to restore v2.0.4 behaviour.</summary>
    [JsonPropertyName("snapshotHourLocal")] public int SnapshotHourLocal { get; set; } = 20;
    [JsonPropertyName("snapshotEveryCycle")] public bool SnapshotEveryCycle { get; set; } = false;
    /// <summary>MONTH-END SNAPSHOT (2.4.6). After the daily run, ask Tally for
    /// its own Trial Balance and Stock Summary AS AT each month-end, so the bank
    /// Stock Statement and the month-end Balance Sheet are Tally's figures for
    /// that date, not today's. Safety: only at or after monthEndHourLocal, only
    /// when the day's sync had no failures, one request at a time with a pause
    /// and a reachability probe before each, a hard timeout, and the whole step
    /// stops for the night on the first problem. A month-end is refreshed nightly
    /// until monthEndRefreshUntilDay of the following month (late entries), then
    /// frozen and never asked again. Off switch: monthEndSnapshotEnabled=false.</summary>
    [JsonPropertyName("monthEndSnapshotEnabled")] public bool MonthEndSnapshotEnabled { get; set; } = true;
    /// <summary>Earliest local hour the month-end step may run (default 21 —
    /// it runs at the end of the 21:00 daily sync, after the day's data).</summary>
    [JsonPropertyName("monthEndHourLocal")] public int MonthEndHourLocal { get; set; } = 21;
    /// <summary>Latest local hour (exclusive) the step may START; 0-6 are also
    /// allowed (overnight). Keeps it out of office hours.</summary>
    [JsonPropertyName("monthEndLatestHourLocal")] public int MonthEndLatestHourLocal { get; set; } = 7;
    /// <summary>Re-capture a month-end nightly until this day of the next month, then freeze it.</summary>
    [JsonPropertyName("monthEndRefreshUntilDay")] public int MonthEndRefreshUntilDay { get; set; } = 20;
    /// <summary>After a month-end is frozen, ask Tally for it again once every this many
    /// days (current financial year only), so an entry changed later in a closed month
    /// reaches the cloud. 0 = never (the old behaviour). Default 7: about one request a
    /// month-end a week, inside the same night window.</summary>
    [JsonPropertyName("monthEndRecheckDays")] public int MonthEndRecheckDays { get; set; } = 7;
    /// <summary>First month-end to back-fill (yyyy-MM-dd). Empty = start of the current financial year.</summary>
    [JsonPropertyName("monthEndBackfillFrom")] public string MonthEndBackfillFrom { get; set; } = "";
    /// <summary>Pause between month-end requests, so Tally's UI thread breathes.</summary>
    [JsonPropertyName("monthEndPauseSeconds")] public int MonthEndPauseSeconds { get; set; } = 30;
    /// <summary>Most month-ends captured in one night (back-fill is spread over nights).</summary>
    [JsonPropertyName("monthEndMaxPerNight")] public int MonthEndMaxPerNight { get; set; } = 8;
    /// <summary>NIGHTLY FULL-YEAR REFRESH (2.5.1). Once a night, inside the month-end
    /// window and after the month-end step, every day of the financial year that
    /// the incremental lookback no longer reaches is read again from the Day
    /// Book. Accounts alter old vouchers (403 August vouchers altered after the
    /// month, Edit Log 29 Oct 2026); without this an altered voucher outside the
    /// lookback stayed stale in the cloud for good (Professional Expenses was
    /// 41,903.81 out from 15 Oct). Days are re-sent whole, so the cloud can also
    /// see what was deleted. Off switch: fullYearRefreshEnabled=false.</summary>
    [JsonPropertyName("fullYearRefreshEnabled")] public bool FullYearRefreshEnabled { get; set; } = true;
    /// <summary>Most days re-read in one night; the rest continue the next night
    /// from where this one stopped. 400 = the whole year in one night.</summary>
    [JsonPropertyName("fullYearRefreshMaxDays")] public int FullYearRefreshMaxDays { get; set; } = 400;
    /// <summary>Computed balances (ledger OPENING/CLOSINGBALANCE, stock item
    /// closing qty/value/rate) force Tally to walk every voucher for every
    /// ledger/item. By default (false) they are requested from Tally once a day
    /// on the snapshot slot and cached per GUID; every other master export
    /// fills the balance columns from that cache. Set true to ask Tally for
    /// fresh balances on EVERY cycle (v2.0.4 behaviour, heavy).</summary>
    [JsonPropertyName("includeMasterBalances")] public bool IncludeMasterBalances { get; set; } = false;
    /// <summary>Also request the legacy LEDGERENTRIES/INVENTORYENTRIES lists in
    /// the voucher export (older Tally builds that do not emit ALL*ENTRIES).
    /// Off by default: requesting both makes Tally serialize every line twice.</summary>
    [JsonPropertyName("voucherFetchLegacyLists")] public bool VoucherFetchLegacyLists { get; set; } = false;
    /// <summary>Idle gap after EVERY Tally request (masters, reports, probes and
    /// voucher windows alike) so the Tally UI thread gets a slice between
    /// requests. 0 disables.</summary>
    [JsonPropertyName("requestPauseSeconds")] public int RequestPauseSeconds { get; set; } = 2;
    /// <summary>How long an active sync waits for a temporarily unavailable Tally server before giving up.</summary>
    [JsonPropertyName("reconnectMaxMinutes")] public int ReconnectMaxMinutes { get; set; } = 30;
    /// <summary>Delay between Tally reachability probes while auto-reconnecting.</summary>
    [JsonPropertyName("reconnectRetrySeconds")] public int ReconnectRetrySeconds { get; set; } = 30;
    /// <summary>Pause between voucher window extractions so the Tally UI gets
    /// breathing room during a long history walk. Tally's XML server shares the
    /// application thread — while a request runs, operators feel it; the gap
    /// between requests is when the UI catches up. 0 disables the pause.</summary>
    [JsonPropertyName("windowPauseSeconds")] public int WindowPauseSeconds { get; set; } = 5;
    /// <summary>Kept for config compatibility. Tally's XML server is single-
    /// threaded and 2 in-flight requests are known to stall TallyPrime, so the
    /// effective concurrency is ALWAYS 1 (see EffectiveMaxConcurrentTallyRequests).</summary>
    [JsonPropertyName("maxConcurrentTallyRequests")] public int MaxConcurrentTallyRequests { get; set; } = 1;
    [JsonPropertyName("gateWaitSeconds")] public int GateWaitSeconds { get; set; } = 120;
    /// <summary>Total timeout/reconnect retries permitted per sync run across ALL
    /// datasets and windows — a stalling Tally ends the cycle instead of being
    /// hammered; the run resumes from checkpoints next cycle.</summary>
    [JsonPropertyName("maxRetriesPerRun")] public int MaxRetriesPerRun { get; set; } = 5;
    [JsonPropertyName("maxResponseMb")] public int MaxResponseMb { get; set; } = 256;

    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveMaxConcurrentTallyRequests => 1;
    [JsonPropertyName("autoDiscoverCompanies")] public bool AutoDiscoverCompanies { get; set; } = true;
    /// <summary>Snapshot reports (Trial Balance, Balance Sheet, P&amp;L, Stock
    /// Summary, outstanding payables/receivables). These are the heaviest
    /// requests the agent makes - each one asks Tally to compute a whole
    /// financial year - and a Force Full Sync runs all six. Turn them OFF on a
    /// machine doing a historical back-fill: the underlying vouchers and
    /// ledgers are extracted anyway, so the reports can be derived downstream,
    /// and skipping them removes the longest stalls from the walk.</summary>
    [JsonPropertyName("enableSnapshots")] public bool EnableSnapshots { get; set; } = true;
    /// <summary>Per-report override of <see cref="EnableSnapshots"/>, keyed by
    /// dataset name (balance_sheet, outstanding_payables, ...). Exists because
    /// the six snapshot reports are NOT equivalent: balance_sheet, profit_loss
    /// and stock_summary make Tally compute across the whole company and have
    /// been observed to hang tally.exe outright, while the two outstanding
    /// reports are needed for AR/AP reconciliation. With a single all-or-nothing
    /// flag the outstandings sit behind balance_sheet in run order and are never
    /// reached at all. A dataset with no entry here falls back to
    /// enableSnapshots, so an existing config file keeps its current behaviour;
    /// enableSnapshots=false still disables every report regardless of entries.</summary>
    [JsonPropertyName("snapshotDatasets")]
    public Dictionary<string, bool>? SnapshotDatasets { get; set; }
    /// <summary>Keep producing the legacy <c>vouchers</c> dataset, which is a
    /// byte-identical copy of <c>day_book</c> — VoucherExtractor adds the same
    /// row object to both. Measured at 170,073 vs 170,056 rows in raw for the
    /// same data. Off by default from v2.1.0; turn on only while something
    /// downstream still reads the <c>vouchers</c> name.</summary>
    [JsonPropertyName("emitLegacyVouchersDataset")]
    public bool EmitLegacyVouchersDataset { get; set; } = false;
    [JsonPropertyName("enableMasters")] public bool EnableMasters { get; set; } = true;
    [JsonPropertyName("enableVouchers")] public bool EnableVouchers { get; set; } = true;
    [JsonPropertyName("enableInventory")] public bool EnableInventory { get; set; } = true;
    [JsonPropertyName("enableGst")] public bool EnableGst { get; set; } = true;
    [JsonPropertyName("enableCostCentres")] public bool EnableCostCentres { get; set; } = true;
    [JsonPropertyName("incrementalLookbackDays")] public int IncrementalLookbackDays { get; set; } = 7;
    /// <summary>Until this day of the month, every incremental sync also re-reads
    /// the WHOLE previous month, whatever the lookback. Month-end entries
    /// (production stock journals, provisions, corrections) are posted late,
    /// and a 30-day lookback stops reaching the 1st of last month by the 1st
    /// of this one. 0 turns it off. Added 2.4.5 after September 2026 had to
    /// be re-sent by hand.</summary>
    [JsonPropertyName("coverPreviousMonthUntilDay")] public int CoverPreviousMonthUntilDay { get; set; } = 20;
    /// <summary>Voucher window size for a history walk — a CHECKPOINT unit, not
    /// a request. Since v2.4.0 the Day Book is fetched one day at a time
    /// (SVCURRENTDATE is its only date control), so a 7-day window is 7 small
    /// requests and one enqueue.
    ///
    /// Measured 2026-09-04: the heaviest day observed was 12.6 MB for 85
    /// vouchers (~148 KB each), against maxResponseMb 256 — roughly 20x
    /// headroom on a single day, and the per-request size no longer grows with
    /// the window at all. The window now only decides how much cheap work a
    /// resumed walk repeats.
    ///
    /// Full 2019-2027 walk: ~2,922 daily requests. With the default 2s
    /// requestPauseSeconds and 5s windowPauseSeconds that is ~2.2 hours of
    /// deliberate pausing plus request time — comfortably an overnight job.
    /// Set both pauses to 0 for a backfill run when nobody is using Tally.</summary>
    [JsonPropertyName("fullSyncChunkDays")] public int FullSyncChunkDays { get; set; } = 7;

    /// <summary>Is this snapshot report enabled? A per-dataset entry wins over
    /// the blanket flag; an absent entry (or absent section) falls back to it.
    /// <see cref="EnableSnapshots"/> remains a master switch: false disables
    /// every report even where an entry says true.</summary>
    public bool IsSnapshotEnabled(string dataset)
    {
        if (!EnableSnapshots) return false;
        if (SnapshotDatasets is { Count: > 0 })
            foreach (var kv in SnapshotDatasets)
                if (string.Equals(kv.Key, dataset, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;

        // v2.3.0: balance_sheet, profit_loss and stock_summary default to FALSE
        // and are not to be re-enabled. Each makes Tally compute across the whole
        // company and each has been observed to hang tally.exe until it was
        // force-closed; all three are now derived downstream from ledgers plus
        // the group hierarchy. Before this, an absent entry fell back to
        // enableSnapshots (true), so a fresh install turned them ON by default.
        // An EXPLICIT entry above still wins, so an operator who deliberately
        // sets one true gets it.
        if (Tally.Extractors.DatasetRegistry.HeavyReports.Contains(dataset)) return false;

        return true;
    }

    public Uri BaseUri => new($"http://{Host}:{Port}/");
}

public sealed class CloudSettings
{
    [JsonPropertyName("ingestionApiUrl")] public string IngestionApiUrl { get; set; } = "";
    [JsonPropertyName("agentId")] public string AgentId { get; set; } = "";
    [JsonPropertyName("companyId")] public string CompanyId { get; set; } = "";
    /// <summary>DPAPI-protected at rest.</summary>
    [JsonPropertyName("apiToken")] public string ApiToken { get; set; } = "";
    [JsonPropertyName("environment")] public string Environment { get; set; } = "Production";
    [JsonPropertyName("uploadBatchMaxRecords")] public int UploadBatchMaxRecords { get; set; } = 5000;
    [JsonPropertyName("heartbeatMinutes")] public int HeartbeatMinutes { get; set; } = 5;
}

public sealed class NotificationSettings
{
    [JsonPropertyName("adminEmail")] public string AdminEmail { get; set; } = "";
    [JsonPropertyName("enableEmailAlerts")] public bool EnableEmailAlerts { get; set; } = true;
    /// <summary>DPAPI-protected at rest (webhook URLs embed tokens).</summary>
    [JsonPropertyName("errorWebhookUrl")] public string ErrorWebhookUrl { get; set; } = "";
    [JsonPropertyName("googleChatWebhookUrl")] public string GoogleChatWebhookUrl { get; set; } = "";
    [JsonPropertyName("slackWebhookUrl")] public string SlackWebhookUrl { get; set; } = "";
    [JsonPropertyName("criticalAlertCooldownMinutes")] public int CriticalAlertCooldownMinutes { get; set; } = 30;
    [JsonPropertyName("summaryIntervalMinutes")] public int SummaryIntervalMinutes { get; set; } = 60;
    [JsonPropertyName("enableDailyHealthSummary")] public bool EnableDailyHealthSummary { get; set; } = true;
    /// <summary>Server-local hour (0-23) for the once-daily remote health summary.</summary>
    [JsonPropertyName("dailyHealthHourLocal")] public int DailyHealthHourLocal { get; set; } = 8;

    // ── SMTP, so email alerting is real rather than implied ─────────────
    // adminEmail and enableEmailAlerts existed long before any code could send
    // mail, which meant the settings screen promised alerts nobody received.
    [JsonPropertyName("smtpHost")] public string SmtpHost { get; set; } = "";
    [JsonPropertyName("smtpPort")] public int SmtpPort { get; set; } = 587;
    [JsonPropertyName("smtpUser")] public string SmtpUser { get; set; } = "";
    /// <summary>DPAPI-protected at rest.</summary>
    [JsonPropertyName("smtpPassword")] public string SmtpPassword { get; set; } = "";
    [JsonPropertyName("smtpFrom")] public string SmtpFrom { get; set; } = "";
    [JsonPropertyName("smtpUseTls")] public bool SmtpUseTls { get; set; } = true;
    /// <summary>Minutes without progress before a running sync counts as
    /// stalled. The 4-Sep stall sat frozen for far longer than this.</summary>
    [JsonPropertyName("stalledAfterMinutes")] public int StalledAfterMinutes { get; set; } = 20;

    // ── Tally watch (2.6.0) ────────────────────────────────────────────
    // Before 2.6.0 Tally was looked at only when a sync started, and "Tally is
    // not running" went out in the hourly summary: the mail arrived after the
    // sync had already failed. The watch looks at Tally on its own timer and
    // warns BEFORE the sync, while there is still time to open it.
    /// <summary>Look at Tally between syncs and warn before a scheduled sync
    /// when it is closed. Off switch.</summary>
    [JsonPropertyName("tallyWatchEnabled")] public bool TallyWatchEnabled { get; set; } = true;
    /// <summary>Minutes between looks at Tally (a connection test; no data is asked for).</summary>
    [JsonPropertyName("tallyCheckMinutes")] public int TallyCheckMinutes { get; set; } = 5;
    /// <summary>How long before a scheduled sync the "Tally is closed" alerts go
    /// out, in minutes, comma separated. One alert per value per sync.</summary>
    [JsonPropertyName("tallyAlertMinutesBefore")] public string TallyAlertMinutesBefore { get; set; } = "60,30";
    /// <summary>When a scheduled sync finds Tally closed: try again every this many minutes.</summary>
    [JsonPropertyName("missedSyncRetryMinutes")] public int MissedSyncRetryMinutes { get; set; } = 10;
    /// <summary>...for this long after the scheduled time, then one "sync missed" alert.</summary>
    [JsonPropertyName("missedSyncRetryWindowMinutes")] public int MissedSyncRetryWindowMinutes { get; set; } = 90;
}

public sealed class AdvancedSettings
{
    [JsonPropertyName("logLevel")] public string LogLevel { get; set; } = "Information";
    [JsonPropertyName("queueDiskLimitMb")] public int QueueDiskLimitMb { get; set; } = 2048;
    [JsonPropertyName("minFreeDiskMb")] public int MinFreeDiskMb { get; set; } = 500;
    [JsonPropertyName("maxUploadRetryMinutes")] public int MaxUploadRetryMinutes { get; set; } = 30;
}
