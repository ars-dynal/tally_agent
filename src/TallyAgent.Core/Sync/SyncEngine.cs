using Microsoft.Extensions.Logging;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Data;
using TallyAgent.Core.Notifications;
using TallyAgent.Core.Notifications;
using TallyAgent.Core.Tally;
using TallyAgent.Core.Tally.Extractors;

namespace TallyAgent.Core.Sync;

using Row = Dictionary<string, object?>;

public sealed record SyncResult(string SyncId, string Status, int DatasetsOk,
    int DatasetsFailed, long RowsExtracted, List<string> Errors);

/// <summary>
/// Orchestrates one sync cycle:
///   • preflight (Tally reachable, company open, disk space)
///   • plan (full-history month chunks on first run; lookback window afterwards)
///   • extract per dataset with per-dataset error isolation
///   • enqueue batches + advance checkpoints atomically per dataset
/// Extraction NEVER waits on the network — upload is a separate worker.
/// </summary>
public sealed class SyncEngine(
    AgentConfig config,
    TallyClient tally,
    MasterExtractor masters,
    VoucherExtractor vouchers,
    ReportExtractor reports,
    BatchBuilder batchBuilder,
    CheckpointRepository checkpoints,
    MasterContentHashRepository masterHashes,
    BatchQueueRepository queue,
    ErrorReporter reporter,
    AgentDatabase db,
    ILogger<SyncEngine> log)
{
    private readonly SyncProgressSnapshot _progress = new();

    /// <summary>What the engine is doing right now. Assigning also publishes the
    /// progress snapshot to disk, so the Management Console can display live
    /// progress without reaching into this process.</summary>
    public string CurrentOperation
    {
        get => _progress.Operation;
        private set
        {
            _progress.Operation = value;
            SyncProgressStore.Write(_progress);
        }
    }

    /// <summary>Bank ledger names reused across cycles while masters are
    /// unchanged (saves a Ledger fetch on every incremental cycle).</summary>
    private HashSet<string>? _bankLedgerCache;

    /// <summary>Checkpoint row that records the last daily master-balance capture.</summary>
    private const string MasterBalancesCheckpoint = "_master_balances";

    /// <summary>The company's BOOKS range (outer bound of what data can exist).
    /// Not the active period, which Tally does not expose over XML; completeness is
    /// proven by per-financial-year counts instead.</summary>
    private (DateOnly From, DateOnly To)? _booksPeriod;

    public Task<SyncResult> RunCycleAsync(string mode, CancellationToken ct) =>
        RunCycleAsync(mode, null, ct);

    /// <summary><paramref name="preflight"/>: a probe the caller just performed
    /// (SyncWorker probes for AgentState/mode anyway) — passing it avoids the
    /// historical double-probe of Tally at the start of every cycle.</summary>
    public async Task<SyncResult> RunCycleAsync(string mode, TallyProbeResult? preflight,
        CancellationToken ct)
    {
        var syncId = Guid.NewGuid().ToString("N")[..12];
        var started = DateTime.UtcNow;
        // A crash mid-run leaves sync_runs.status='running' forever; mark such
        // rows abandoned so the console never shows a phantom active run and
        // nothing can key decisions off a stale 'running' row.
        MarkAbandonedRuns();
        PruneRunHistory();
        // Arm the per-run Tally retry budget (Phase F8): timeouts/reconnects
        // across ALL datasets and windows share one bounded pool this cycle.
        tally.ResetRunBudget(config.Tally.MaxRetriesPerRun);
        reports.BeginCycle();
        RecordRunStart(syncId, mode);
        _progress.SyncId = syncId;
        _progress.Mode = mode;
        _progress.Status = "running";
        _progress.Message = "";
        _progress.StartedUtc = DateTime.UtcNow.ToString("O");
        _progress.DatasetsDone = 0;
        _progress.DatasetsTotal = 0;
        _progress.WindowsDone = 0;
        _progress.WindowsTotal = 0;
        _progress.Rows = 0;
        _progress.RangeFrom = config.Tally.ExtractionStartDate;
        _progress.RangeTo = string.IsNullOrWhiteSpace(config.Tally.ExtractionEndDate)
            ? "today" : config.Tally.ExtractionEndDate;
        var errorList = new List<string>();
        // Dataset -> why it did not load. The console must be able to NAME the
        // failures; "14 of 30" tells an operator nothing about which 16.
        var failedDatasets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? windowFrom = null, windowTo = null;
        var extractedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int ok = 0, failed = 0;
        long totalRows = 0;

        try
        {
            // ── Preflight ──────────────────────────────────────────
            CurrentOperation = "preflight";
            CheckDiskSpace();

            // Force Full Sync with a configured company: reset the checkpoint
            // BEFORE the probe, so the request survives even if Tally happens to
            // be closed right now. Auto-discovery resets once, after the probe.
            if (mode == "full-forced" && !string.IsNullOrWhiteSpace(config.Tally.Company))
                ResetVoucherCheckpoint(config.Tally.Company);

            var probe = preflight ?? await tally.ProbeAsync(ct);
            if (!probe.Ok)
            {
                if (mode == "full-forced" && string.IsNullOrWhiteSpace(config.Tally.Company))
                {
                    // Auto-discover company: the reset hasn't happened yet — re-arm
                    // the trigger so the request isn't silently lost.
                    try
                    {
                        File.WriteAllText(Path.Combine(AgentInfo.TriggerDir, "force-full.trigger"),
                            DateTime.UtcNow.ToString("O"));
                    }
                    catch { /* best effort */ }
                }
                var category = probe.Category ?? ErrorCategory.TallyNotRunning;
                await reporter.ReportAsync(category, ErrorSeverity.Error,
                    probe.Error ?? "Tally probe failed",
                    operation: "preflight", ct: CancellationToken.None);
                _progress.Status = "failed";
                _progress.Message = probe.Error ?? "Tally unavailable";
                RecordRunFinish(syncId, "failed", 0, probe.Error);
                return new SyncResult(syncId, "failed", 0, 0, 0, [probe.Error ?? "Tally unavailable"]);
            }

            var company = ResolveCompany(probe.Companies);

            // ── Active period ─────────────────────────────────────
            // Tally bounds EVERY export by the company's active period (Alt+F2)
            // no matter what SVFROMDATE/SVTODATE say, and a request outside it
            // returns a valid, EMPTY response with no error. Six years of
            // vouchers once looked empty for three weeks because of exactly
            // this. Anyone with the Tally UI open can change it mid-run, so it
            // is read at the start of every run rather than configured.
            _booksPeriod = await tally.GetBooksPeriodAsync(ct);
            if (_booksPeriod is { } bp)
                log.LogInformation(
                    "Tally books range: {From:yyyy-MM-dd}..{To:yyyy-MM-dd}. This is NOT the active " +
                    "period (Alt+F2), which Tally does not expose over XML and which is inferred " +
                    "from the dates it actually serves.", bp.From, bp.To);
            else
                log.LogWarning("Tally did not report a books range — the outer-bound guard is " +
                    "inactive this run.");

            var enabled = DatasetRegistry.Enabled(config.Tally);
            log.LogInformation("Sync {SyncId} ({Mode}) starting: company='{Company}', {N} datasets",
                syncId, mode, company, enabled.Count);
            _progress.Company = company;
            _progress.DatasetsTotal = enabled.Count;

            // Configured-company force-full already reset above. Only the
            // auto-discovery path still needs a reset here.
            if (mode == "full-forced" && string.IsNullOrWhiteSpace(config.Tally.Company))
                ResetVoucherCheckpoint(company);

            // ── AlterID change gate (best-effort; null ⇒ always extract) ──
            (long Masters, long Vouchers)? alterIds = null;
            if (mode == "incremental")
            {
                try { alterIds = await tally.GetCompanyAlterIdsAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogDebug("AlterID gate unavailable ({Msg}) — extracting unconditionally", ex.Message);
                }
            }
            var mastersUnchanged = alterIds is { } a1 &&
                checkpoints.Get("_alter_gate_masters", company)?.LastAlterId == a1.Masters;
            var vouchersUnchanged = alterIds is { } a2 &&
                checkpoints.Get("_alter_gate_vouchers", company)?.LastAlterId == a2.Vouchers;

            // ── Masters & snapshots ────────────────────────────────
            // v2.0.5: the two gates are INDEPENDENT. v2.0.4 skipped masters only
            // when masters AND vouchers were both unchanged — so one voucher
            // entry during the day re-exported all 15 master tables plus the
            // full-FY snapshot reports every cycle. Masters now run only when a
            // master changed; snapshots run on their own daily slot.
            // Computed balances (ledger opening/closing, stock closing qty/value/
            // rate) are asked from Tally on the same daily slot as the snapshots
            // and cached per GUID; other cycles fill them from the cache.
            var balancesDue = ShouldRunSnapshot(MasterBalancesCheckpoint, company, mode, out var balWhy);
            masters.BeginCycle(company, fetchBalances: balancesDue,
                asOf: DateOnly.FromDateTime(DateTime.Today));
            var runMasters = !mastersUnchanged;
            if (!runMasters)
                log.LogInformation("AlterID gate: no master changes — skipping master collections" +
                    (balancesDue ? " (ledgers/stock_items still run for the daily balance capture)" : ""));
            else
                log.LogDebug("Master balances this cycle: {Mode} ({Why})", balancesDue ? "fetch" : "cache", balWhy);
            var balanceDatasetsOk = 0;
            var runEnded = false;
            foreach (var ds in enabled.Where(d => d.Kind is DatasetKind.Master or DatasetKind.Snapshot))
            {
                ct.ThrowIfCancellationRequested();
                var isBalanceDataset = ds.Name is "ledgers" or "stock_items";
                if (ds.Kind == DatasetKind.Master && !runMasters && !(balancesDue && isBalanceDataset)) continue;
                if (ds.Kind == DatasetKind.Snapshot && !ShouldRunSnapshot(ds.Name, company, mode, out var why))
                {
                    log.LogDebug("Snapshot {Dataset} skipped: {Why}", ds.Name, why);
                    continue;
                }
                _progress.DatasetsDone++;
                _progress.Rows = totalRows;
                CurrentOperation = $"extract:{ds.Name}";
                try
                {
                    var rows = await ExtractMasterOrSnapshot(ds.Name, ct);
                    extractedCounts[ds.Name] = rows.Count;
                    totalRows += rows.Count;

                    // Dataset-aware empty-result handling (§G/§7): an empty
                    // SNAPSHOT report (trial_balance, balance_sheet, …) is a
                    // suspicious outcome, not a success — do NOT advance its
                    // checkpoint (it retries next cycle) and surface a grouped
                    // warning. Most Masters may legitimately be empty, but a
                    // few may not: opening_bills checkpointed silently on zero
                    // rows for months because the guard was keyed on Kind alone.
                    if (rows.Count == 0 && DatasetRegistry.ExpectsRows(ds))
                    {
                        log.LogWarning("Dataset {Dataset} returned 0 rows where rows were expected — " +
                            "checkpoint NOT advanced; will retry next cycle", ds.Name);
                        await reporter.ReportAsync(ErrorCategory.UnexpectedException,
                            ErrorSeverity.Warning,
                            $"Dataset '{ds.Name}' returned 0 rows where rows were expected " +
                            "(report and fallback both empty).",
                            operation: CurrentOperation, dataset: ds.Name, ct: CancellationToken.None);
                        continue;
                    }

                    EnqueueMasterOrSnapshot(ds, company, syncId, rows);
                    ok++;
                    if (balancesDue && isBalanceDataset) balanceDatasetsOk++;
                }
                catch (TallyException tex) when (tex.IsRunEnding)
                {
                    // Tally is busy/exhausted: stop asking it for anything this cycle.
                    failed++;
                    await HandleDatasetErrorAsync(ds.Name, tex, errorList, failedDatasets);
                    runEnded = true;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    await HandleDatasetErrorAsync(ds.Name, ex, errorList, failedDatasets);
                }
            }

            // Mark the daily balance capture done only when both balance-bearing
            // datasets succeeded (or are disabled) so a failed one is retried.
            if (balancesDue && balanceDatasetsOk >= enabled.Count(d => d.Name is "ledgers" or "stock_items"))
                checkpoints.Upsert(new SyncCheckpoint(MasterBalancesCheckpoint, company,
                    null, null, null, DateTime.UtcNow.ToString("O"), true));

            // A refused report that fell back still produced rows, so the cycle
            // succeeds — but the reason it took the long way round must reach a
            // human rather than living only in the source column.
            foreach (var refusal in reports.RefusalsThisCycle)
                await reporter.ReportAsync(ErrorCategory.TallyRequestRejected,
                    ErrorSeverity.Warning, refusal,
                    operation: "extract:reports", ct: CancellationToken.None);

            // Do not silently certify a full baseline when strongly related
            // datasets contradict each other. These checks are deliberately
            // conservative and only flag impossible/suspicious combinations.
            if (!mastersUnchanged)
            {
                var validationErrors = ValidateExtractionCounts(extractedCounts);
                foreach (var warning in validationErrors)
                {
                    failed++;
                    errorList.Add(warning);
                    log.LogWarning("Data-quality validation: {Message}", warning);
                    await reporter.ReportAsync(ErrorCategory.UnexpectedException, ErrorSeverity.Error,
                        warning, operation: "validate:master-snapshots", ct: CancellationToken.None);
                }
            }

            // ── Vouchers (windowed Day Book fan-out) ───────────────
            if (!runEnded && enabled.Any(d => d.Kind == DatasetKind.Voucher))
            {
                var plan = PlanVouchers(company);

                // A configured extractionStartDate that can no longer do anything
                // is a trap: the operator believes they have moved the range and
                // nothing happens. Say it in the log every cycle it is true.
                if (!string.IsNullOrWhiteSpace(config.Tally.ExtractionStartDate) &&
                    SyncPlanner.ExtractionStartDateIsInert(checkpoints.Get("_vouchers_window", company)))
                    log.LogWarning(
                        "extractionStartDate is set to {Date} but has NO effect: the full-history " +
                        "sync for '{Company}' has already completed, and the setting is only read " +
                        "while it is outstanding. Run Re-extract All History to apply it.",
                        config.Tally.ExtractionStartDate, company);

                // The walk is finished but was never RECORDED as finished: the
                // frontier reached the target, so the planner returns no windows,
                // so the window loop - the only thing that sets FullSyncDone -
                // never runs. Latch it here or the agent replans a full extract
                // on every run for ever.
                if (plan.WalkComplete)
                {
                    var done = checkpoints.Get("_vouchers_window", company);
                    checkpoints.Upsert(new SyncCheckpoint("_vouchers_window", company,
                        done?.LastFromDate, done?.LastToDate,
                        SyncPlanner.NewestFirstCheckpointMarker,
                        DateTime.UtcNow.ToString("O"), FullSyncDone: true));
                    log.LogInformation(
                        "Full history walk is complete (frontier {Frontier} reached target " +
                        "{Target:yyyy-MM-dd}) — checkpoint latched; later runs will be incremental.",
                        done?.LastFromDate ?? "?", plan.TargetStart);
                }

                var skipVouchers = vouchersUnchanged && !plan.IsFullSync;
                if (skipVouchers)
                {
                    log.LogInformation("AlterID gate: no voucher changes — skipping voucher extraction");
                    var todayD = DateOnly.FromDateTime(DateTime.Today);
                    AdvanceVoucherWindowCheckpoint(company, todayD, todayD);
                }
                else if (plan.RecoveredGapDays > 0)
                {
                    log.LogWarning(
                        "Recovering {Days}-day extraction gap beyond the {Lookback}-day lookback " +
                        "(agent or Tally was unavailable). Missed days are being re-extracted.",
                        plan.RecoveredGapDays, config.Tally.IncrementalLookbackDays);
                    await reporter.ReportAsync(ErrorCategory.ServiceStopped, ErrorSeverity.Warning,
                        $"Extraction gap of {plan.RecoveredGapDays} day(s) beyond the lookback window " +
                        "detected and recovered — verify the agent/Tally uptime.",
                        operation: "plan:vouchers", ct: CancellationToken.None);
                }

                if (!skipVouchers && plan.Windows.Count > 0)
                {
                    HashSet<string> bankLedgers;
                    if (_bankLedgerCache is { } cachedBanks && !runMasters)
                        bankLedgers = cachedBanks;
                    else
                    {
                        try { bankLedgers = await masters.BankLedgerNames(ct); _bankLedgerCache = bankLedgers; }
                        catch (TallyException tex) when (tex.IsRunEnding) { throw; }
                        catch { bankLedgers = _bankLedgerCache ?? []; }
                    }
                    var voucherBudget = tally.VoucherRequestTimeout;

                    // Adaptive windowing: a window that times out is split in half
                    // and retried down to single-day windows.
                    _progress.WindowsDone = 0;
                    _progress.WindowsTotal = plan.Windows.Count;
                    var pending = new Queue<(DateOnly From, DateOnly To)>(plan.Windows);
                    while (pending.Count > 0)
                    {
                        var (from, to) = pending.Dequeue();
                        ct.ThrowIfCancellationRequested();
                        _progress.WindowsDone++;
                        // Adaptive splitting can add windows mid-run, so the
                        // total is recomputed rather than fixed up front.
                        _progress.WindowsTotal = _progress.WindowsDone + pending.Count;
                        _progress.Rows = totalRows;
                        CurrentOperation = $"extract:vouchers {from:yyyy-MM-dd}..{to:yyyy-MM-dd}";
                        try
                        {
                            // Everything below uses the CLAMPED to-date, so the
                            // checkpoint records what was actually extracted and
                            // the trimmed tail is picked up on the next run
                            // rather than being skipped for good.
                            var winTo = ClampToBooksRange(from, to, "this voucher window");
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            var result = await vouchers.ExtractWindow(from, winTo, bankLedgers, ct);
                            sw.Stop();
                            GuardWindowWasHonoured(result, from, winTo);
                            var wf = from.ToString("yyyy-MM-dd");
                            var wt = winTo.ToString("yyyy-MM-dd");

                            foreach (var (name, rows) in FanOut(result, config.Tally.EmitLegacyVouchersDataset))
                            {
                                if (!enabled.Any(d => d.Name == name)) continue;
                                totalRows += rows.Count;
                                EnqueueAndCheckpoint(name, company, syncId, rows, wf, wt,
                                    fullDone: false);
                            }
                            windowFrom ??= from.ToString("yyyy-MM-dd");
                            windowTo = winTo.ToString("yyyy-MM-dd");
                            AdvanceVoucherWindowCheckpoint(company, from, winTo, plan.TargetStart);
                            RecordWindowCoverage(syncId, "vouchers", from, winTo,
                                result.VoucherHeaders.Count, result.MinVoucherDate,
                                result.MaxVoucherDate, "completed");
                            ok++;

                            // Adaptive-down windowing: a window that succeeded but
                            // used more than 60% of its budget is a timeout waiting
                            // to happen on the next (often busier) month. Halve the
                            // remaining windows now instead of discovering it the
                            // expensive way. Windows never grow within a run.
                            var days = winTo.DayNumber - from.DayNumber + 1;
                            if (days > 1 && pending.Count > 0 &&
                                sw.Elapsed > voucherBudget * 0.6)
                            {
                                var newChunk = Math.Max(1, days / 2);
                                log.LogWarning(
                                    "Window {From}..{To} took {Secs:F0}s (>60% of the {Budget:F0}s budget) — " +
                                    "shrinking remaining windows to {Chunk} day(s)",
                                    from, to, sw.Elapsed.TotalSeconds, voucherBudget.TotalSeconds, newChunk);
                                ReChunk(pending, newChunk, newestFirst: plan.TargetStart is not null);
                            }

                            // Low-impact mode: give the Tally UI room to breathe
                            // between windows (its XML server shares the app
                            // thread — the gap is when operators' screens catch up).
                            if (pending.Count > 0 && config.Tally.WindowPauseSeconds > 0)
                                await Task.Delay(
                                    TimeSpan.FromSeconds(config.Tally.WindowPauseSeconds), ct);
                        }
                        catch (TallyException tex) when (
                            tex.Category == ErrorCategory.TallyTimeout && !tex.IsRunEnding && to > from)
                        {
                            var mid = from.AddDays((to.DayNumber - from.DayNumber) / 2);
                            var secondFrom = mid.AddDays(1);

                            // IMPORTANT: every MEL template placeholder has a
                            // corresponding argument. v2.0.0 repeated {From}/{To}
                            // without arguments and the logger itself crashed here.
                            log.LogWarning(
                                "Window {OriginalFrom}..{OriginalTo} timed out — splitting into " +
                                "{FirstFrom}..{FirstTo} and {SecondFrom}..{SecondTo}",
                                from, to, from, mid, secondFrom, to);

                            var rest = pending.ToList();
                            pending.Clear();
                            if (plan.TargetStart is not null)
                            {
                                // Newest-first walk: extract the newer half first.
                                pending.Enqueue((secondFrom, to));
                                pending.Enqueue((from, mid));
                            }
                            else
                            {
                                // Forward incremental: keep chronological order.
                                pending.Enqueue((from, mid));
                                pending.Enqueue((secondFrom, to));
                            }
                            foreach (var w in rest) pending.Enqueue(w);
                            // Every later window of the old size would time out the
                            // same way — shrink them all to the new half size now.
                            ReChunk(pending, Math.Max(1, (mid.DayNumber - from.DayNumber + 1)),
                                newestFirst: plan.TargetStart is not null);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            failed++;
                            RecordWindowCoverage(syncId, "vouchers", from, to, 0, null, null, "failed");
                            await HandleDatasetErrorAsync($"vouchers[{from:yyyy-MM-dd}..{to:yyyy-MM-dd}]", ex, errorList, failedDatasets);
                            break; // resume from the last successful checkpoint next cycle
                        }
                    }
                }
            }

            // ── Month-end snapshots (2.4.6) ───────────────────────────────
            // Last, after the day's data is extracted and queued, and only when
            // the day's sync had no failures: a struggling Tally is never asked
            // for more. Its own problems never change this run's status.
            if (failed == 0)
                await RunMonthEndSnapshotsAsync(company, syncId, mode, ct);
            // ── Nightly full-year refresh (2.5.1) ─────────────────────────
            if (failed == 0)
                await RunFullYearRefreshAsync(company, syncId, enabled, ct);

            // Advance AlterID gate watermarks only after a fully successful cycle.
            if (alterIds is { } finalIds && failed == 0)
            {
                checkpoints.Upsert(new SyncCheckpoint("_alter_gate_masters", company,
                    null, null, finalIds.Masters, DateTime.UtcNow.ToString("O"), true));
                checkpoints.Upsert(new SyncCheckpoint("_alter_gate_vouchers", company,
                    null, null, finalIds.Vouchers, DateTime.UtcNow.ToString("O"), true));
            }

            var status = failed == 0 ? "success" : ok > 0 ? "partial" : "failed";
            // ATTEMPTED MEANS ATTEMPTED. A cycle the AlterID gate waved through --
            // nothing changed in Tally, nothing asked for -- used to be recorded as
            // "0 of 30 datasets" and raised the 'sync incomplete' alert every hour
            // (14 Sep 2026: seventeen alerts for a company nobody had posted to).
            // Only datasets actually asked for count, and an untouched run says why.
            var attempted = ok + failed;
            var unchanged = status == "success" && attempted == 0 && alterIds is not null;
            _progress.Status = status;
            _progress.Rows = totalRows;
            _progress.Message = errorList.Count > 0 ? string.Join("; ", errorList)
                : unchanged ? "No changes in Tally since the last sync (AlterID unchanged) — nothing to load." : "";
            RecordRunFinish(syncId, status, totalRows,
                errorList.Count > 0 ? string.Join("; ", errorList) : null,
                windowFrom, windowTo, attempted, ok, failedDatasets);
            if (unchanged)
                log.LogInformation("Sync {SyncId}: no changes in Tally since the last sync — nothing to load", syncId);
            log.LogInformation("Sync {SyncId} {Status}: {Rows} rows, {Ok} ok, {Failed} failed ({Elapsed:F0}s)",
                syncId, status, totalRows, ok, failed, (DateTime.UtcNow - started).TotalSeconds);
            return new SyncResult(syncId, status, ok, failed, totalRows, errorList);
        }
        catch (OperationCanceledException)
        {
            _progress.Status = "cancelled";
            _progress.Rows = totalRows;
            _progress.Message = "service stopping";
            RecordRunFinish(syncId, "cancelled", totalRows, "service stopping");
            throw;
        }
        catch (Exception ex)
        {
            await reporter.ReportAsync(ErrorCategory.UnexpectedException, ErrorSeverity.Critical,
                ex.Message, ex.StackTrace, operation: CurrentOperation, ct: CancellationToken.None);
            _progress.Status = "failed";
            _progress.Rows = totalRows;
            _progress.Message = ex.Message;
            RecordRunFinish(syncId, "failed", totalRows, ex.Message);
            return new SyncResult(syncId, "failed", ok, failed + 1, totalRows, [ex.Message]);
        }
        finally
        {
            masters.EndCycle();   // release cached Ledger/StockItem documents
            reports.EndCycle();
            CurrentOperation = "idle";
        }
    }

    // ── planning ──────────────────────────────────────────────────

    /// <summary>Snapshot reports (full-FY TB/BS/P&amp;L/Stock Summary and the
    /// outstanding balances) are the heaviest requests the agent makes. They
    /// run: every cycle only if tally.snapshotEveryCycle; otherwise on Force
    /// Full Sync, when the dataset has never been extracted, or once per
    /// server-local day at/after tally.snapshotHourLocal. Per-dataset, so a
    /// snapshot that timed out is retried next cycle without re-running the
    /// ones that already succeeded today.</summary>
    // ── month-end snapshots (2.4.6) ───────────────────────────────

    // "_v2" since 2.4.7: the 2.4.6 captures of 15 Oct 2026 were accepted by the
    // ingestion API but refused by the raw loader (dataset names not yet in its
    // registry), so they never reached BigQuery. New keys make every month-end
    // "never captured" once, and the next run re-sends Apr..Sep as new batches.
    // "_v6" since 2.5.3: Bills Payable joined the month-end step, so Apr..Oct are
    // captured once more (as 2.5.0 did for Bills Receivable).
    public const string MonthEndCheckpointPrefix = "_month_end_v6:";
    private const string MonthEndStepCheckpoint = "_month_end_step_v5";

    /// <summary>
    /// Tally's own Trial Balance and Stock Summary AS AT each due month-end
    /// (see <see cref="MonthEndPlanner"/>). The Stock Summary is the report the
    /// agent's notes call heavy, so every safety the plan agreed is here:
    ///   1. only outside office hours (monthEndHourLocal .. monthEndLatestHourLocal);
    ///   2. at most once per night (12-hour guard), at most monthEndMaxPerNight months;
    ///   3. a reachability probe before every request and a pause after it;
    ///   4. the snapshot request budget, never retried at the same size;
    ///   5. the FIRST problem ends the step for the night - nothing more is asked
    ///      of a slow Tally - and is reported as a warning (morning email);
    ///   6. a Stock Summary that did not come from the DATED report is not
    ///      uploaded: the collection fallback ignores the date and would publish
    ///      today's stock as a month-end figure.
    /// Rows carry as_of / period_from; the batch window is FY start .. month-end.
    /// </summary>
    private async Task RunMonthEndSnapshotsAsync(string company, string syncId, string mode,
        CancellationToken ct)
    {
        var s = config.Tally;
        if (!s.MonthEndSnapshotEnabled) return;
        var now = DateTime.Now;
        if (!MonthEndPlanner.InWindow(now.Hour, s.MonthEndHourLocal, s.MonthEndLatestHourLocal))
        {
            log.LogDebug("Month-end snapshot: outside its window ({Hour}:00)", now.Hour);
            return;
        }
        var step = checkpoints.Get(MonthEndStepCheckpoint, company);
        if (step?.LastSuccessUtc is { } lastStep
            && DateTime.TryParse(lastStep, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lastStepUtc)
            && DateTime.UtcNow - lastStepUtc.ToUniversalTime() < TimeSpan.FromHours(12))
        {
            log.LogDebug("Month-end snapshot: already attempted tonight");
            return;
        }

        var today = DateOnly.FromDateTime(now);
        var backfill = DateOnly.TryParse(s.MonthEndBackfillFrom, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var bf)
            ? bf : MonthEndPlanner.FinancialYearStart(today);
        var due = MonthEndPlanner.Due(today, backfill, s.MonthEndRefreshUntilDay, s.MonthEndMaxPerNight,
            m => LastMonthEndCapture(m, company), s.MonthEndRecheckDays);
        checkpoints.Upsert(new SyncCheckpoint(MonthEndStepCheckpoint, company, null, null, null,
            DateTime.UtcNow.ToString("O"), true));
        if (due.Count == 0)
        {
            log.LogInformation("Month-end snapshot: nothing due (every month-end is frozen or fresh)");
            return;
        }
        log.LogInformation("Month-end snapshot ({Mode}): {N} due - {List}", mode, due.Count,
            string.Join(", ", due.Select(d => d.ToString("dd-MMM-yyyy"))));

        var pause = TimeSpan.FromSeconds(Math.Max(0, s.MonthEndPauseSeconds));
        foreach (var m in due)
        {
            ct.ThrowIfCancellationRequested();
            var fy = MonthEndPlanner.FinancialYearStart(m);
            var from = fy.ToString("yyyy-MM-dd");
            var to = m.ToString("yyyy-MM-dd");
            try
            {
                CurrentOperation = $"month-end:{to} trial balance";
                await EnsureTallyAnswersAsync(ct);
                var tb = await reports.TrialBalance(fy, m, ct);
                if (tb.Count == 0)
                    throw new InvalidOperationException($"Trial Balance as at {to} returned no rows");
                StampMonthEnd(tb, from, to);
                EnqueueAndCheckpoint("trial_balance_month_end", company, syncId, tb, from, to, fullDone: true);
                await Task.Delay(pause, ct);

                CurrentOperation = $"month-end:{to} stock summary";
                await EnsureTallyAnswersAsync(ct);
                var st = await reports.StockSummary(fy, m, ct);
                var undated = st.Count(r => !string.Equals(r.GetValueOrDefault("source") as string, "report",
                    StringComparison.OrdinalIgnoreCase));
                if (st.Count == 0 || undated > 0)
                    throw new InvalidOperationException(
                        $"Stock Summary as at {to} did not come from Tally's dated report " +
                        $"({st.Count} rows, {undated} from the undated fallback) - not uploaded, " +
                        "because the fallback ignores the date and would publish today's stock");
                StampMonthEnd(st, from, to);
                EnqueueAndCheckpoint("stock_summary_month_end", company, syncId, st, from, to, fullDone: true);
                await Task.Delay(pause, ct);

                // 2.4.9: Tally's DETAILED Trial Balance as at the month-end (sub-groups
                // and ledgers), so month-end balances are Tally's own, not worked back.
                CurrentOperation = $"month-end:{to} detailed trial balance";
                await EnsureTallyAnswersAsync(ct);
                var lb = await reports.LedgerBalancesAsAt(fy, m, ct);
                if (lb.Count == 0)
                    throw new InvalidOperationException($"Detailed Trial Balance as at {to} returned no rows");
                StampMonthEnd(lb, from, to);
                EnqueueAndCheckpoint("ledger_balances_month_end", company, syncId, lb, from, to, fullDone: true);
                await Task.Delay(pause, ct);

                // 2.5.0: Tally's own Bills Receivable AS AT the month-end -- the book
                // debts on the bank statement. Proven by hand 16 Oct 00:31: 1-Apr..31-Aug
                // returned 13,42,24,879.16, Tally's screen to the paisa. Only the dated
                // REPORT is uploaded; the Bills collection fallback is not proven dated.
                CurrentOperation = $"month-end:{to} bills receivable";
                await EnsureTallyAnswersAsync(ct);
                var br = await reports.Bills("Bills Receivable", "Sundry Debtors", fy, m, ct);
                var brUndated = br.Count(r => !string.Equals(r.GetValueOrDefault("source") as string, "report",
                    StringComparison.OrdinalIgnoreCase));
                if (br.Count == 0 || brUndated > 0)
                    throw new InvalidOperationException(
                        $"Bills Receivable as at {to} did not come from Tally's dated report " +
                        $"({br.Count} rows, {brUndated} from the fallback) - not uploaded");
                StampMonthEnd(br, from, to);
                EnqueueAndCheckpoint("bills_receivable_month_end", company, syncId, br, from, to, fullDone: true);
                await Task.Delay(pause, ct);

                // 2.5.3: Tally's own Bills Payable AS AT the month-end -- the
                // supplier-wise ageing Accounts asked for (17 Nov 2026). Its due
                // date is Tally's: bill date + the bill's credit period, which
                // defaults from the supplier ledger. Same rule as Bills
                // Receivable: only rows from the dated REPORT are uploaded.
                CurrentOperation = $"month-end:{to} bills payable";
                await EnsureTallyAnswersAsync(ct);
                var bp = await reports.Bills("Bills Payable", "Sundry Creditors", fy, m, ct);
                var bpUndated = bp.Count(r => !string.Equals(r.GetValueOrDefault("source") as string, "report",
                    StringComparison.OrdinalIgnoreCase));
                if (bp.Count == 0 || bpUndated > 0)
                    throw new InvalidOperationException(
                        $"Bills Payable as at {to} did not come from Tally's dated report " +
                        $"({bp.Count} rows, {bpUndated} from the fallback) - not uploaded");
                StampMonthEnd(bp, from, to);
                EnqueueAndCheckpoint("bills_payable_month_end", company, syncId, bp, from, to, fullDone: true);

                checkpoints.Upsert(new SyncCheckpoint(MonthEndCheckpointPrefix + to, company, from, to, null,
                    DateTime.UtcNow.ToString("O"), true));
                log.LogInformation("Month-end snapshot as at {To}: {Tb} trial-balance rows, {St} stock rows, {Lb} detailed rows, {Br} receivable bills, {Bp} payable bills",
                    to, tb.Count, st.Count, lb.Count, br.Count, bp.Count);
                await Task.Delay(pause, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = $"Month-end snapshot as at {m:dd-MMM-yyyy} stopped for tonight: {ex.Message}. " +
                              "Nothing more was asked of Tally; it is retried tomorrow night. " +
                              "If Tally is not responding in the morning, restart it before office hours.";
                log.LogWarning("{Message}", message);
                await reporter.ReportAsync(
                    ex is TallyException tex ? tex.Category : ErrorCategory.UnexpectedException,
                    ErrorSeverity.Warning, message, operation: CurrentOperation, dataset: "month_end",
                    ct: CancellationToken.None);
                break;
            }
        }
    }

    private const string FullYearRefreshStep = "_full_year_refresh_step";
    public const string FullYearRefreshFrontier = "_full_year_refresh_frontier";
    /// <summary>The last pass that reached the end: LastFromDate..LastToDate, finished at LastSuccessUtc.</summary>
    public const string FullYearRefreshComplete = "_full_year_refresh_complete";

    /// <summary>
    /// 2.5.1. Re-read, from the Day Book, every day of the financial year that the
    /// incremental lookback no longer reaches -- so a voucher Accounts alter or
    /// delete weeks later reaches the cloud. Same request as the daily sync (one
    /// day at a time), same upload, same per-voucher "latest wins" downstream.
    /// Safety, as the month-end step: night window only, once per night, a
    /// probe before each week, a pause between weeks, at most
    /// fullYearRefreshMaxDays a night (it resumes the next night), and the FIRST
    /// problem ends the step for the night. Days go up WHOLE, so the cloud can
    /// tell a deleted voucher from one that was not asked for.
    /// </summary>
    private async Task RunFullYearRefreshAsync(string company, string syncId,
        IReadOnlyCollection<DatasetDefinition> enabled, CancellationToken ct)
    {
        var s = config.Tally;
        if (!s.FullYearRefreshEnabled || !s.EnableVouchers) return;
        var now = DateTime.Now;
        if (!MonthEndPlanner.InWindow(now.Hour, s.MonthEndHourLocal, s.MonthEndLatestHourLocal))
        {
            log.LogDebug("Full-year refresh: outside its window ({Hour}:00)", now.Hour);
            return;
        }
        var step = checkpoints.Get(FullYearRefreshStep, company);
        if (step?.LastSuccessUtc is { } lastStep
            && DateTime.TryParse(lastStep, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lastUtc)
            && DateTime.UtcNow - lastUtc.ToUniversalTime() < TimeSpan.FromHours(12))
        {
            log.LogDebug("Full-year refresh: already run tonight");
            return;
        }
        checkpoints.Upsert(new SyncCheckpoint(FullYearRefreshStep, company, null, null, null,
            DateTime.UtcNow.ToString("O"), true));

        var today = DateOnly.FromDateTime(now);
        var start = MonthEndPlanner.FinancialYearStart(today);
        if (SyncPlanner.TryParseIsoDate(s.ExtractionStartDate) is { } es && es > start) start = es;
        // The incremental sync already re-reads the lookback (and the previous
        // month until coverPreviousMonthUntilDay); this covers everything older.
        var end = today.AddDays(-Math.Max(1, s.IncrementalLookbackDays) - 1);
        if (end < start)
        {
            log.LogInformation("Full-year refresh: the lookback already covers the year");
            return;
        }
        // Resume where the last night stopped; start over once the year is done.
        // 2.6.0: a complete pass is followed by a NEW pass from the start of the
        // year (FullYearRefreshPlanner has the defect this replaces).
        var fr = checkpoints.Get(FullYearRefreshFrontier, company);
        var tonight = FullYearRefreshPlanner.Tonight(start, end, SyncPlanner.TryParseIsoDate(fr?.LastToDate),
            fr is { FullSyncDone: true }, s.FullYearRefreshMaxDays);
        if (tonight is null) return;
        var (from, last) = tonight.Value;
        log.LogInformation("Full-year refresh: re-reading {From:dd-MMM-yyyy} to {To:dd-MMM-yyyy}", from, last);

        HashSet<string> bankLedgers;
        try { bankLedgers = _bankLedgerCache ?? await masters.BankLedgerNames(ct); _bankLedgerCache = bankLedgers; }
        catch (TallyException tex) when (tex.IsRunEnding) { throw; }
        catch { bankLedgers = _bankLedgerCache ?? []; }

        var names = enabled.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pause = TimeSpan.FromSeconds(Math.Clamp(s.MonthEndPauseSeconds / 6, 0, 10));
        var days = 0;
        var vouchersRead = 0;
        for (var wFrom = from; wFrom <= last; wFrom = wFrom.AddDays(7))
        {
            ct.ThrowIfCancellationRequested();
            var wTo = wFrom.AddDays(6);
            if (wTo > last) wTo = last;
            try
            {
                CurrentOperation = $"full-year refresh {wFrom:yyyy-MM-dd}..{wTo:yyyy-MM-dd}";
                await EnsureTallyAnswersAsync(ct);
                var result = await vouchers.ExtractWindow(wFrom, wTo, bankLedgers, ct);
                GuardWindowWasHonoured(result, wFrom, wTo);
                var wf = wFrom.ToString("yyyy-MM-dd");
                var wt = wTo.ToString("yyyy-MM-dd");
                var now2 = DateTime.UtcNow;
                foreach (var (name, rows) in FanOut(result, s.EmitLegacyVouchersDataset))
                {
                    if (!names.Contains(name)) continue;
                    // Enqueued without moving the daily sync's checkpoints: this
                    // step re-reads, it does not advance anything.
                    batchBuilder.BuildAndEnqueue(name, company, syncId, rows, now2, now2,
                        wf, wt, config.Cloud.UploadBatchMaxRecords);
                }
                RecordWindowCoverage(syncId, "vouchers", wFrom, wTo,
                    result.VoucherHeaders.Count, result.MinVoucherDate, result.MaxVoucherDate, "completed");
                checkpoints.Upsert(new SyncCheckpoint(FullYearRefreshFrontier, company,
                    start.ToString("yyyy-MM-dd"), wt, null, DateTime.UtcNow.ToString("O"), wTo >= end));
                // 2.6.0: when a pass reaches the end, keep what it covered and when,
                // so the Manager and the heartbeat can say "last complete pass".
                if (wTo >= end)
                    checkpoints.Upsert(new SyncCheckpoint(FullYearRefreshComplete, company,
                        start.ToString("yyyy-MM-dd"), wt, null, DateTime.UtcNow.ToString("O"), true));
                days += wTo.DayNumber - wFrom.DayNumber + 1;
                vouchersRead += result.VoucherHeaders.Count;
                await Task.Delay(pause, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = $"Full-year refresh stopped for tonight at {wFrom:dd-MMM-yyyy}: {ex.Message}. " +
                              "It resumes from there tomorrow night; the day's sync is not affected.";
                log.LogWarning("{Message}", message);
                await reporter.ReportAsync(
                    ex is TallyException tex ? tex.Category : ErrorCategory.UnexpectedException,
                    ErrorSeverity.Warning, message, operation: CurrentOperation, dataset: "full_year_refresh",
                    ct: CancellationToken.None);
                break;
            }
        }
        log.LogInformation("Full-year refresh: {Days} days re-read, {Vouchers} vouchers re-sent", days, vouchersRead);
    }

    private async Task EnsureTallyAnswersAsync(CancellationToken ct)
    {
        var probe = await tally.ProbeAsync(ct);
        if (!probe.Ok)
            throw new InvalidOperationException($"Tally did not answer the probe: {probe.Error}");
    }

    private static void StampMonthEnd(List<Row> rows, string periodFrom, string asOf)
    {
        foreach (var r in rows)
        {
            r["as_of"] = asOf;
            r["period_from"] = periodFrom;
        }
    }

    private DateOnly? LastMonthEndCapture(DateOnly monthEnd, string company)
    {
        var cp = checkpoints.Get(MonthEndCheckpointPrefix + monthEnd.ToString("yyyy-MM-dd"), company);
        return cp?.LastSuccessUtc is { } t
            && DateTime.TryParse(t, null, System.Globalization.DateTimeStyles.RoundtripKind, out var utc)
            ? DateOnly.FromDateTime(utc.ToLocalTime()) : null;
    }

    private bool ShouldRunSnapshot(string dataset, string company, string mode, out string reason)
    {
        if (config.Tally.SnapshotEveryCycle) { reason = "snapshotEveryCycle"; return true; }
        if (mode == "full-forced") { reason = "force full sync"; return true; }
        var cp = checkpoints.Get(dataset, company);
        if (cp?.LastSuccessUtc is null) { reason = "never extracted"; return true; }

        var now = DateTime.Now;
        var lastLocal = DateTime.TryParse(cp.LastSuccessUtc, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var lastUtc)
            ? lastUtc.ToLocalTime() : DateTime.MinValue;
        if (lastLocal.Date == now.Date) { reason = "already extracted today"; return false; }
        if (now.Hour < Math.Clamp(config.Tally.SnapshotHourLocal, 0, 23))
        { reason = $"daily slot starts at {config.Tally.SnapshotHourLocal:00}:00"; return false; }
        reason = "daily slot";
        return true;
    }

    /// <summary>Re-split every pending window wider than <paramref name="chunkDays"/>
    /// into chunks of that size, preserving walk direction and order.</summary>
    internal static void ReChunk(Queue<(DateOnly From, DateOnly To)> pending, int chunkDays, bool newestFirst)
    {
        chunkDays = Math.Max(1, chunkDays);
        var rest = pending.ToList();
        pending.Clear();
        foreach (var (from, to) in rest)
        {
            if (to.DayNumber - from.DayNumber + 1 <= chunkDays) { pending.Enqueue((from, to)); continue; }
            var pieces = new List<(DateOnly, DateOnly)>();
            for (var f = from; f <= to; f = f.AddDays(chunkDays))
            {
                var t = f.AddDays(chunkDays - 1);
                if (t > to) t = to;
                pieces.Add((f, t));
            }
            if (newestFirst) pieces.Reverse();
            foreach (var pc in pieces) pending.Enqueue(pc);
        }
    }

    public List<(DateOnly From, DateOnly To)> PlanVoucherWindows(string company)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var cp = checkpoints.Get("_vouchers_window", company);
        return SyncPlanner.PlanVoucherWindows(config.Tally, cp, today).Windows;
    }

    public VoucherPlan PlanVouchers(string company) =>
        SyncPlanner.PlanVoucherWindows(config.Tally,
            checkpoints.Get("_vouchers_window", company),
            DateOnly.FromDateTime(DateTime.Today));

    private void ResetVoucherCheckpoint(string company)
    {
        checkpoints.Upsert(new SyncCheckpoint("_vouchers_window", company,
            null, null, null, null, FullSyncDone: false));
        // Force Full Sync means "send everything again", so the master skip must
        // forget what it believes is already in the warehouse — otherwise the
        // re-walk would quietly ship vouchers and no masters.
        try { masterHashes.Clear(company); }
        catch (Exception ex)
        {
            log.LogWarning("Could not clear master content hashes ({Msg}) — " +
                "unchanged masters may be skipped during this re-walk", ex.Message);
        }
        log.LogWarning("Force Full Sync — voucher checkpoint reset for '{Company}'", company);
    }

    private void AdvanceVoucherWindowCheckpoint(string company, DateOnly from, DateOnly to,
        DateOnly? fullSyncTarget = null)
    {
        var existing = checkpoints.Get("_vouchers_window", company);

        if (fullSyncTarget is { } target)
        {
            // Newest-first history walk: LastFromDate is the backward frontier
            // (oldest date extracted so far), LastToDate the newest covered date.
            // The walk is complete when the frontier reaches the target start.
            var existingFrom = SyncPlanner.TryParseIsoDate(existing?.LastFromDate);
            var existingTo = SyncPlanner.TryParseIsoDate(existing?.LastToDate);
            var frontier = existingFrom is { } ef && ef < from ? ef : from;
            var top = existingTo is { } et && et > to ? et : to;
            checkpoints.Upsert(new SyncCheckpoint(
                "_vouchers_window", company,
                frontier.ToString("yyyy-MM-dd"),
                top.ToString("yyyy-MM-dd"),
                SyncPlanner.NewestFirstCheckpointMarker,
                DateTime.UtcNow.ToString("O"),
                FullSyncDone: frontier <= target));
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Today);
        var fullDone = (existing?.FullSyncDone ?? false) || to >= today;
        checkpoints.Upsert(new SyncCheckpoint(
            "_vouchers_window", company,
            existing?.LastFromDate ?? from.ToString("yyyy-MM-dd"),
            to.ToString("yyyy-MM-dd"),
            existing?.LastAlterId, DateTime.UtcNow.ToString("O"), fullDone));
    }

    // ── extraction dispatch ───────────────────────────────────────

    private async Task<List<Row>> ExtractMasterOrSnapshot(string dataset, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var fyStart = new DateOnly(today.Month >= 4 ? today.Year : today.Year - 1, 4, 1);

        // Snapshot reports are computed over fyStart..today; masters are not
        // date-ranged and are unaffected.
        if (DatasetRegistry.All.FirstOrDefault(d => d.Name == dataset)?.Kind == DatasetKind.Snapshot)
            today = ClampToBooksRange(fyStart, today, $"the {dataset} report range");

        return dataset switch
        {
            "companies" => await masters.Companies(ct),
            "groups" => await masters.Groups(ct),
            "ledgers" => await masters.Ledgers(ct),
            "voucher_types" => await masters.VoucherTypes(ct),
            "cost_centres" => await masters.CostCentres(ct),
            "cost_categories" => await masters.CostCategories(ct),
            "currencies" => await masters.Currencies(ct),
            "uom" => await masters.Units(ct),
            "gst_rates" => await masters.GstRates(ct),
            "stock_groups" => await masters.StockGroups(ct),
            "stock_items" => await masters.StockItems(ct),
            "godowns" => await masters.Godowns(ct),
            "stock_standard_costs" => await masters.StockStandardCosts(ct),
            "stock_standard_prices" => await masters.StockStandardPrices(ct),
            "trial_balance" => await reports.TrialBalance(fyStart, today, ct),
            "trial_balance_detailed" => await reports.TrialBalanceDetailed(fyStart, today, ct),
            "balance_sheet" => await reports.BalanceSheet(fyStart, today, ct),
            "profit_loss" => await reports.ProfitLoss(fyStart, today, ct),
            "stock_summary" => await reports.StockSummary(fyStart, today, ct),
            "outstanding_payables" => await reports.Outstanding("Sundry Creditors", today, ct),
            "outstanding_receivables" => await reports.Outstanding("Sundry Debtors", today, ct),
            _ => throw new InvalidOperationException($"Unknown dataset '{dataset}'"),
        };
    }

    /// <summary>
    /// Fail loudly when the requested range falls outside Tally's active period.
    ///
    /// This is an ERROR, not a log line, precisely because the symptom is
    /// silence: Tally answers a request outside its active period with a valid,
    /// EMPTY response. Without this the dataset checkpoints on nothing and the
    /// run reports success. The actual period is printed in the message because
    /// the fix is a person pressing Alt+F2 in Tally.
    /// </summary>
    /// <summary>
    /// Trim a requested range to the end of Tally's books, and return the
    /// to-date to actually use.
    ///
    /// CLAMP, DO NOT REJECT. The incremental window always ends TODAY, while
    /// Tally's books always end at the last voucher anyone entered. So on any
    /// morning before the first voucher of the day is posted, the request
    /// overshoots the books by a day or two — and the old guard rejected the
    /// WHOLE window, including the days that were valid and did exist.
    /// Observed 2026-09-05: vouchers[29-Aug..05-Sep] refused outright because
    /// the books ended 04-Sep, so a week of real data did not load while the run
    /// still reported "Failed batches: 0".
    ///
    /// A guard that refuses valid data to protect against invalid data is worse
    /// than no guard.
    ///
    /// What still errors, because it is the thing this guard exists for — an
    /// operator having narrowed the active period (Alt+F2):
    ///   • a FROM-date outside the books, which cannot be served at all;
    ///   • a clamp that leaves nothing behind (from is past the books end).
    /// </summary>
    private DateOnly ClampToBooksRange(DateOnly from, DateOnly to, string what)
    {
        if (_booksPeriod is not { } p) return to;        // unknown ⇒ cannot judge

        var (outcome, clamped) = SyncPlanner.ClampToBooks(from, to, p.From, p.To);
        switch (outcome)
        {
            case SyncPlanner.BooksClamp.Ok:
                return clamped;

            case SyncPlanner.BooksClamp.Trimmed:
                log.LogInformation(
                    "Clamped {What} to the end of Tally's books: {From:yyyy-MM-dd}..{To:yyyy-MM-dd} " +
                    "→ {From:yyyy-MM-dd}..{Clamped:yyyy-MM-dd} ({Days} day(s) trimmed). The books " +
                    "end {BooksTo:yyyy-MM-dd} because that is the last voucher entered, not because " +
                    "the period is narrow.",
                    what, from, to, from, clamped, to.DayNumber - clamped.DayNumber, p.To);
                return clamped;

            case SyncPlanner.BooksClamp.BeforeBooksStart:
                throw new TallyException(ErrorCategory.TallyActivePeriodTooNarrow,
                    $"Tally's books begin {p.From:dd-MMM-yyyy}, after the start of {what} " +
                    $"({from:dd-MMM-yyyy} to {to:dd-MMM-yyyy}). Nothing before the books start can " +
                    "be served, so this would have extracted nothing and reported success. Widen " +
                    "the period in Tally (Alt+F2) if the data should be there.");

            default:
                throw new TallyException(ErrorCategory.TallyActivePeriodTooNarrow,
                    $"Tally's books end {p.To:dd-MMM-yyyy}, before the start of {what} " +
                    $"({from:dd-MMM-yyyy} to {to:dd-MMM-yyyy}). Clamping would leave an empty window.");
        }
    }

    /// <summary>
    /// EVERY voucher Tally returns must fall inside the window that was asked
    /// for. One that does not means the date scoping has regressed.
    ///
    /// This guard had to be re-derived for v2.4.0, because the previous one
    /// could no longer fire. It worked by noticing Tally OVER-serving a window —
    /// which was the symptom of the bug being fixed. Under a mechanism that
    /// honours the window, over-serving never happens, so the old guard would
    /// have passed silently forever while quietly protecting nothing. A guard
    /// that cannot fire is worse than no guard, because people trust it.
    ///
    /// So the polarity is inverted. Out-of-window rows used to be expected and
    /// tolerated (skipped client-side); now a single one is an alarm. The same
    /// evidence, read the other way round, and it is checked on every window of
    /// every run rather than depending on a failure to reveal itself.
    ///
    /// The client-side skip in VoucherExtractor stays as the second line of
    /// defence: even when this fires, no out-of-window row reaches a dataset.
    /// </summary>
    private void GuardWindowWasHonoured(VoucherExtractor.DayBookResult result,
        DateOnly from, DateOnly to)
    {
        if (result.OutOfWindowCount == 0) return;

        throw new TallyException(ErrorCategory.TallyWindowNotHonoured,
            $"Window {from:dd-MMM-yyyy}..{to:dd-MMM-yyyy} was not honoured: Tally returned " +
            $"{result.OutOfWindowCount} voucher(s) dated {result.ServedMinDate}..{result.ServedMaxDate}, " +
            "outside the requested range. Each request asks for exactly ONE day via SVCURRENTDATE, " +
            "so any other date means the mechanism has regressed — check that the Day Book request " +
            "still sends SVCURRENTDATE (the Day Book ignores SVFROMDATE/SVTODATE entirely), that " +
            "TallyEnvelopes.Report() still sends TALLYREQUEST=Export with TYPE=Data and ID=<report>, " +
            "and that no diagnostic probe has injected TDL into the live Tally session without a " +
            "restart afterwards. NOT checkpointed.");
    }

    private static List<string> ValidateExtractionCounts(IReadOnlyDictionary<string, int> counts)
    {
        var errors = new List<string>();
        int Count(string name) => counts.TryGetValue(name, out var n) ? n : -1;

        var ledgers = Count("ledgers");
        var groups = Count("groups");
        if (ledgers > 0 && groups == 0)
            errors.Add($"groups returned 0 rows while ledgers returned {ledgers}; group extraction is likely incomplete");

        var stockItems = Count("stock_items");
        var stockCosts = Count("stock_standard_costs");
        var stockPrices = Count("stock_standard_prices");
        if (stockItems == 0 && (stockCosts > 0 || stockPrices > 0))
            errors.Add($"stock_items returned 0 rows while standard costs/prices returned {Math.Max(stockCosts, 0)}/{Math.Max(stockPrices, 0)} rows");

        if (ledgers > 0)
        {
            foreach (var report in new[] { "trial_balance", "balance_sheet", "profit_loss" })
                if (Count(report) == 0)
                    errors.Add($"{report} returned 0 rows while ledgers returned {ledgers}; report extraction requires review");
        }

        if (stockItems > 0 && Count("stock_summary") == 0)
            errors.Add($"stock_summary returned 0 rows while stock_items returned {stockItems}");

        return errors;
    }

    /// <summary>Split one Day Book response into its datasets.
    ///
    /// <paramref name="emitLegacyVouchers"/> (v2.1.0): VoucherExtractor adds the
    /// SAME row object to both <c>Vouchers</c> and <c>DayBook</c>
    /// (<c>result.Vouchers.Add(flat); result.DayBook.Add(new Row(flat))</c>), so
    /// the two datasets are byte-identical by construction — measured at 170,073
    /// and 170,056 rows in raw. Off by default: <c>day_book</c> is the Tally
    /// report this data actually is, and <c>vouchers</c> is a second copy of it
    /// under an older name. Set <c>emitLegacyVouchersDataset: true</c> to keep
    /// producing it while anything downstream still reads it.</summary>
    private static IEnumerable<(string Name, List<Row> Rows)> FanOut(
        VoucherExtractor.DayBookResult r, bool emitLegacyVouchers)
    {
        if (emitLegacyVouchers) yield return ("vouchers", r.Vouchers);
        yield return ("voucher_headers", r.VoucherHeaders);
        yield return ("voucher_lines", r.VoucherLines);
        yield return ("bill_allocations", r.BillAllocations);
        yield return ("bank_allocations", r.BankAllocations);
        yield return ("cost_centre_allocations", r.CostCentreAllocations);
        yield return ("inventory_entries", r.InventoryEntries);
        yield return ("day_book", r.DayBook);
        yield return ("bank_book", r.BankBook);
        yield return ("sales_register", r.SalesRegister);
        yield return ("purchase_register", r.PurchaseRegister);
        yield return ("sales_invoice_lines", r.SalesInvoiceLines);
        yield return ("voucher_guid_manifest", r.Manifest);
    }

    // ── persistence helpers ───────────────────────────────────────

    private List<string> EnqueueAndCheckpoint(string dataset, string company, string syncId,
        List<Row> rows, string? windowFrom, string? windowTo, bool fullDone)
    {
        var now = DateTime.UtcNow;
        var ids = batchBuilder.BuildAndEnqueue(dataset, company, syncId, rows, now, now,
            windowFrom, windowTo, config.Cloud.UploadBatchMaxRecords);
        checkpoints.Upsert(new SyncCheckpoint(dataset, company, windowFrom, windowTo,
            null, now.ToString("O"), fullDone));
        return ids;
    }

    /// <summary>
    /// Enqueue one master/snapshot dataset, skipping the upload when a MASTER's
    /// content is byte-identical to the last extraction the cloud acknowledged.
    ///
    /// Masters are re-extracted every cycle by design (they are cheap
    /// collections), but they were also re-UPLOADED every cycle unchanged:
    /// ~10,757 rows an hour, ~247,000 redundant rows across the back-fill.
    ///
    /// Three rules make this safe against the failure mode that matters —
    /// masters silently not uploading, which nothing would notice:
    ///   • only a CONFIRMED hash (every batch acked) can suppress an upload;
    ///   • the checkpoint still advances on a skip, so a skip is a success, not
    ///     a gap that looks like a stall;
    ///   • the hash excludes _sync_id/_sync_timestamp, which change on every
    ///     upload by construction (see <see cref="MasterContentHash"/>).
    /// Snapshots are never skipped: they are dated as-of values, and a report
    /// that happens to repeat is still evidence for that day.
    /// </summary>
    private void EnqueueMasterOrSnapshot(DatasetDefinition ds, string company, string syncId,
        List<Row> rows)
    {
        if (ds.Kind != DatasetKind.Master || rows.Count == 0)
        {
            EnqueueAndCheckpoint(ds.Name, company, syncId, rows, null, null, fullDone: true);
            return;
        }

        var hash = MasterContentHash.Compute(ds.Name, company, rows);
        string? confirmed;
        try
        {
            confirmed = masterHashes.ConfirmedHash(ds.Name, company);
        }
        catch (Exception ex)
        {
            // The skip is an optimisation; never let it cost an upload.
            log.LogWarning("Master content hash unavailable for {Dataset} ({Msg}) — uploading",
                ds.Name, ex.Message);
            EnqueueAndCheckpoint(ds.Name, company, syncId, rows, null, null, fullDone: true);
            return;
        }

        if (confirmed == hash)
        {
            checkpoints.Upsert(new SyncCheckpoint(ds.Name, company, null, null, null,
                DateTime.UtcNow.ToString("O"), true));
            log.LogInformation(
                "Dataset {Dataset} unchanged since the last acknowledged upload " +
                "({Rows} rows, hash {Hash}) — upload skipped", ds.Name, rows.Count, hash[..12]);
            return;
        }

        var ids = EnqueueAndCheckpoint(ds.Name, company, syncId, rows, null, null, fullDone: true);
        try { masterHashes.RecordPending(ds.Name, company, hash, ids); }
        catch (Exception ex)
        {
            // Losing the hash only costs one redundant upload next cycle.
            log.LogWarning("Could not record content hash for {Dataset} ({Msg})", ds.Name, ex.Message);
        }
    }

    private string ResolveCompany(IReadOnlyList<string> openCompanies)
    {
        if (!string.IsNullOrWhiteSpace(config.Tally.Company)) return config.Tally.Company;
        if (config.Tally.AutoDiscoverCompanies && openCompanies.Count > 0) return openCompanies[0];
        throw new TallyException(ErrorCategory.TallyCompanyNotOpen,
            "No Tally company configured and auto-discovery found none open.");
    }

    private void CheckDiskSpace()
    {
        var drive = new DriveInfo(Path.GetPathRoot(AgentInfo.DataDir)!);
        var freeMb = drive.AvailableFreeSpace / (1024 * 1024);
        if (freeMb < config.Advanced.MinFreeDiskMb)
            throw new TallyException(ErrorCategory.DiskSpaceLow,
                $"Only {freeMb} MB free on {drive.Name}; minimum is {config.Advanced.MinFreeDiskMb} MB. " +
                "Extraction paused to protect the machine.");

        var stats = queue.GetStats();
        if (stats.TotalQueueBytes > (long)config.Advanced.QueueDiskLimitMb * 1024 * 1024)
            throw new TallyException(ErrorCategory.DiskSpaceLow,
                $"Local queue is {stats.TotalQueueBytes / (1024 * 1024)} MB " +
                $"(limit {config.Advanced.QueueDiskLimitMb} MB). Uploads must drain before extracting more.");
    }

    private async Task HandleDatasetErrorAsync(string dataset, Exception ex, List<string> errorList,
        Dictionary<string, string>? failedDatasets = null)
    {
        failedDatasets?.TryAdd(dataset, PlainLanguage.Explain(ex));
        var category = ex is TallyException tex ? tex.Category : ErrorCategory.UnexpectedException;
        var severity = category == ErrorCategory.DiskSpaceLow ? ErrorSeverity.Critical : ErrorSeverity.Error;
        await reporter.ReportAsync(category, severity, ex.Message, ex.StackTrace,
            operation: CurrentOperation, dataset: dataset, ct: CancellationToken.None);
        errorList.Add($"{dataset}: {ex.Message}");
        log.LogError(ex, "Dataset {Dataset} failed", dataset);
    }

    /// <summary>Durable per-window coverage evidence (§G12): requested window,
    /// actual min/max voucher dates seen, record count, run id and status.
    /// Historical completeness is judged from THIS table — never from
    /// aggregate record counts (§G13).</summary>
    private void RecordWindowCoverage(string syncId, string dataset, DateOnly from, DateOnly to,
        int records, string? minDate, string? maxDate, string status)
    {
        try
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO window_coverage
                  (run_id, dataset, window_from, window_to, records, min_date, max_date,
                   status, completed_utc)
                VALUES ($r,$d,$wf,$wt,$n,$min,$max,$s,$ts)
                """;
            cmd.Parameters.AddWithValue("$r", syncId);
            cmd.Parameters.AddWithValue("$d", dataset);
            cmd.Parameters.AddWithValue("$wf", from.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$wt", to.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$n", records);
            cmd.Parameters.AddWithValue("$min", (object?)minDate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$max", (object?)maxDate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            log.LogWarning("Window coverage not recorded ({Msg})", ex.Message);
        }
    }

    /// <summary>A crashed process leaves sync_runs.status='running' forever.
    /// Called at cycle start (under the sync lease) so stale rows become
    /// 'abandoned' — visible, but never mistaken for an active run.</summary>
    private void MarkAbandonedRuns()
    {
        try
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sync_runs SET status='abandoned',
                       error_message=COALESCE(error_message,'process terminated mid-run')
                WHERE status='running'
                """;
            var n = cmd.ExecuteNonQuery();
            if (n > 0) log.LogWarning("Marked {N} stale 'running' sync run(s) as abandoned", n);
        }
        catch (Exception ex)
        {
            log.LogWarning("Stale-run cleanup failed ({Msg})", ex.Message);
        }
    }

    /// <summary>Run history answers "did last night work?", so 30 days is
    /// plenty and an unbounded table on an operator's machine is not.</summary>
    private void PruneRunHistory()
    {
        try
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sync_runs WHERE started_utc < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", DateTime.UtcNow.AddDays(-30).ToString("O"));
            var n = cmd.ExecuteNonQuery();
            if (n > 0) log.LogDebug("Pruned {N} sync run(s) older than 30 days", n);
        }
        catch (Exception ex) { log.LogWarning("Run-history prune failed ({Msg})", ex.Message); }
    }

    private void RecordRunStart(string syncId, string mode)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sync_runs (sync_id, mode, started_utc, status)
            VALUES ($id,$m,$ts,'running')
            """;
        cmd.Parameters.AddWithValue("$id", syncId);
        cmd.Parameters.AddWithValue("$m", mode);
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private void RecordRunFinish(string syncId, string status, long rows, string? error,
        string? windowFrom = null, string? windowTo = null,
        int attempted = 0, int succeeded = 0,
        IReadOnlyDictionary<string, string>? failedDatasets = null)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sync_runs SET finished_utc=$ts, status=$st, rows_total=$rows, error_message=$err,
                   window_from=$wf, window_to=$wt, datasets_attempted=$att,
                   datasets_succeeded=$ok, records_queued=$rows, datasets_failed=$failed
            WHERE sync_id=$id
            """;
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$st", status);
        cmd.Parameters.AddWithValue("$rows", rows);
        cmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wf", (object?)windowFrom ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wt", (object?)windowTo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$att", attempted);
        cmd.Parameters.AddWithValue("$ok", succeeded);
        cmd.Parameters.AddWithValue("$failed", failedDatasets is { Count: > 0 }
            ? string.Join("\n", failedDatasets.Select(kv => $"{kv.Key}: {kv.Value}"))
            : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$id", syncId);
        cmd.ExecuteNonQuery();
    }
}
