using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Notifications;

namespace TallyAgent.Core.Tally;

public sealed record TallyProbeResult(bool Ok, IReadOnlyList<string> Companies, string? Error,
    ErrorCategory? Category = null);

/// <summary>
/// HTTP transport to the local TallyPrime XML server.
///
/// SERVER PROTECTION (fix/tally-agent-server-protection):
/// Tally's XML server shares the application thread and must be treated as a
/// constrained dependency. Every HTTP request from EVERY process (service,
/// Manager test button, CLI test-tally / capture-xml) funnels through
/// <see cref="PostOnceAsync"/>, which holds:
///   1. an in-process gate (SemaphoreSlim, default concurrency 1, max 2), and
///   2. a cross-process gate (exclusive lock file under ProgramData\locks —
///      released by the OS if the holder crashes),
/// for the FULL request/response lifecycle. Gate waits are bounded and
/// cancellation-aware; a gate timeout surfaces as the transient
/// <see cref="ErrorCategory.TallyBusy"/> — never a second concurrent request.
///
/// RUNAWAY-WORK PROTECTION:
///  • timeout ladder (10/30/60s ± jitter) is bounded per request AND debits a
///    per-run retry budget (<see cref="ResetRunBudget"/>) — a stalling Tally
///    cannot be hammered indefinitely across datasets/windows;
///  • a client-side timeout aborts only our socket while Tally keeps working,
///    so auto-reconnect now TCP-probes first and only re-sends the full
///    request once the port answers again — no full-payload polling;
///  • cancellation is never retried; all waits honour the caller token.
///
/// DRAIN-AFTER-TIMEOUT (v2.0.5):
///  A client-side timeout only closes OUR socket — Tally keeps computing the
///  abandoned export on its single XML thread. Sending the next request
///  straight away (a retry, a split window, the next dataset) just queues it
///  behind that work, times out again, and piles more abandoned work onto
///  Tally: that cascade is what operators experienced as "Tally stuck". A TCP
///  probe cannot detect it because the listener accepts connections while
///  busy. So after ANY timeout the client sends a tiny CompanyList request
///  with a long budget and waits for it to answer before anything else is
///  sent: because Tally serves requests serially, that answer arrives only
///  once the abandoned work has drained. If even the drain times out, the
///  request fails NON-retryably and the cycle ends — Tally gets to recover.
/// </summary>
public sealed class TallyClient : IDisposable
{
    private static readonly TimeSpan[] TimeoutRetryBackoff =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    private static readonly TimeSpan GatePollInterval = TimeSpan.FromMilliseconds(250);

    private readonly HttpClient _http;
    private readonly ILogger<TallyClient> _log;
    private readonly TallySettings _settings;
    private readonly SemaphoreSlim _localGate;
    private readonly string _gateLockPath;
    private int _runRetryBudget = int.MaxValue;
    /// <summary>Set when a request timed out; the next request must first
    /// wait for Tally to finish the abandoned work.</summary>
    private volatile bool _needsDrain;
    private TimeSpan _lastTimedOutBudget = TimeSpan.Zero;

    /// <summary>Injectable delay for deterministic offline tests (no real sleeps).</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    public TallyClient(TallySettings settings, ILogger<TallyClient> log, HttpClient? http = null,
        string? gateLockDirOverride = null)
    {
        _settings = settings;
        _log = log;
        _http = http ?? new HttpClient();
        // Timeouts are enforced per request (PostOnceAsync) so heavy voucher
        // windows can use a longer budget than light master/report calls.
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _localGate = new SemaphoreSlim(settings.EffectiveMaxConcurrentTallyRequests,
                                       settings.EffectiveMaxConcurrentTallyRequests);
        var lockDir = gateLockDirOverride ?? Path.Combine(AgentInfo.DataDir, "locks");
        Directory.CreateDirectory(lockDir);
        _gateLockPath = Path.Combine(lockDir, "tally-gate.lock");
    }

    public string Company => _settings.Company;
    public bool FetchLegacyVoucherLists => _settings.VoucherFetchLegacyLists;
    public bool IncludeMasterBalances => _settings.IncludeMasterBalances;

    /// <summary>Request budget for windowed voucher extraction — the heaviest
    /// Tally call. Never below the general request timeout.</summary>
    public TimeSpan VoucherRequestTimeout =>
        TimeSpan.FromSeconds(Math.Max(_settings.RequestTimeoutSeconds,
            _settings.VoucherTimeoutSeconds));

    /// <summary>Request budget for full-financial-year snapshot reports.</summary>
    public TimeSpan SnapshotRequestTimeout =>
        TimeSpan.FromSeconds(Math.Max(_settings.RequestTimeoutSeconds,
            _settings.SnapshotTimeoutSeconds));

    /// <summary>True while Tally is believed to still be working on a request
    /// the agent abandoned (timed out). Cleared by a successful drain.</summary>
    public bool NeedsDrain => _needsDrain;

    /// <summary>Injectable "is this the drain probe" marker for tests.</summary>
    internal const string DrainEnvelopeId = "<ID>CompanyList</ID>";

    /// <summary>Arm the per-run retry budget (call at the start of each sync
    /// cycle). Every timeout-retry and reconnect-resend debits it; when it is
    /// exhausted the current request fails with a NON-retryable TallyTimeout so
    /// the run ends cleanly and resumes from its checkpoint next cycle.</summary>
    public void ResetRunBudget(int totalRetries) =>
        _runRetryBudget = Math.Max(0, totalRetries);

    /// <summary>Fast TCP probe + company list. Distinguishes "not running" from
    /// "port blocked" from "company not open" from "company mismatch".</summary>
    public async Task<TallyProbeResult> ProbeAsync(CancellationToken ct = default)
    {
        // 1. raw TCP reachability (cheap; does not consume the request gate)
        if (!await TryTcpProbeAsync(ct))
            return new TallyProbeResult(false, [],
                $"Nothing is listening on {_settings.Host}:{_settings.Port}. " +
                "Ensure TallyPrime is running and 'TallyPrime acts as' is set to 'Both' or 'Server' " +
                "(F1 > Settings > Connectivity > Client/Server configuration).",
                ErrorCategory.TallyNotRunning);

        // 2. XML company list (gated like every other request)
        try
        {
            var doc = await PostOnceAsync(TallyEnvelopes.CompanyList(), null, ct);
            var companies = doc.Descendants("NAME")
                .Select(e => e.Value.Trim())
                .Where(v => v.Length > 0)
                .Distinct()
                .ToList();

            if (!string.IsNullOrWhiteSpace(_settings.Company) &&
                !companies.Contains(_settings.Company, StringComparer.OrdinalIgnoreCase))
            {
                // Distinct operator-actionable conditions (§E4): no company open
                // at all vs a DIFFERENT company open than the configured one.
                return companies.Count == 0
                    ? new TallyProbeResult(false, companies,
                        $"No company is open in Tally (expected '{_settings.Company}').",
                        ErrorCategory.TallyCompanyNotOpen)
                    : new TallyProbeResult(false, companies,
                        $"Configured company '{_settings.Company}' is not among the open companies. " +
                        $"Open: {string.Join(", ", companies)}",
                        ErrorCategory.TallyCompanyMismatch);
            }

            return new TallyProbeResult(true, companies, null);
        }
        catch (TallyException tex)
        {
            return new TallyProbeResult(false, [], tex.Message, tex.Category);
        }
    }

    /// <summary>POST an envelope and return the RAW sanitized response text —
    /// used by the capture-xml diagnostics verb to persist real Tally responses
    /// as validation fixtures (ARCHITECTURE §8.4 extraction-validation gate).</summary>
    public async Task<string> PostRawAsync(string envelope, CancellationToken ct = default)
    {
        var doc = await PostAsync(envelope, ct);
        return doc.ToString(SaveOptions.None);
    }

    /// <summary>Company-wide AlterID watermarks for the configured company —
    /// (masters, vouchers), or null when the Tally build doesn't expose them
    /// (callers must treat null as "always changed").</summary>
    public async Task<(long Masters, long Vouchers)?> GetCompanyAlterIdsAsync(CancellationToken ct = default)
    {
        var doc = await PostAsync(TallyEnvelopes.CompanyAlterIds(_settings.Company), ct);
        foreach (var el in doc.Descendants("COMPANY"))
        {
            var name = TallyXml.Text(el, "NAME");
            if (!string.IsNullOrWhiteSpace(_settings.Company) &&
                !name.Equals(_settings.Company, StringComparison.OrdinalIgnoreCase))
                continue;
            var m = TallyXml.Int(el, "ALTMSTID");
            var v = TallyXml.Int(el, "ALTVCHID");
            if (m > 0 || v > 0) return (m, v);
        }
        return null;
    }

    /// <summary>
    /// How many vouchers Tally itself holds in a date range, and their extent.
    ///
    /// This is the INDEPENDENT number a completed walk is measured against.
    /// Without it "the sync finished" only ever means "the agent stopped", and
    /// truncation is invisible — which is the failure this project keeps
    /// rediscovering.
    ///
    /// Uses a literal-date TDL filter (see
    /// <see cref="TallyEnvelopes.VoucherDatesForCounting"/>): ##SVFromDate does
    /// not resolve here, and a filter referencing it is silently inert.
    /// </summary>
    public async Task<(int Count, string? MinDate, string? MaxDate)> CountVouchersAsync(
        DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var doc = await PostAsync(TallyEnvelopes.VoucherDatesForCounting(from, to, _settings.Company),
            VoucherRequestTimeout, maxTimeoutRetries: 0, ct);

        string? min = null, max = null;
        var n = 0;
        foreach (var el in doc.Descendants())
        {
            if (!el.Name.LocalName.Equals("DATE", StringComparison.OrdinalIgnoreCase)) continue;
            var iso = TallyXml.Date(new XElement("X", new XElement("DATE", el.Value)), "DATE");
            if (iso is null) continue;
            n++;
            if (min is null || string.CompareOrdinal(iso, min) < 0) min = iso;
            if (max is null || string.CompareOrdinal(iso, max) > 0) max = iso;
        }
        return (n, min, max);
    }

    /// <summary>
    /// The company's BOOKS range — the outer bound of what data can exist.
    ///
    /// This is NOT the active period. Measured on the Tally server: the agent
    /// read 2019-04-01..2026-09-04 from STARTINGFROM/ENDINGAT while Tally's own
    /// Gateway showed an active period of 1-Apr-26 to 31-Mar-27. Tally does not
    /// appear to expose the Alt+F2 period over XML at all, so it is INFERRED
    /// from what Tally actually serves — see
    /// <c>SyncEngine.NoteServedVoucherRange</c>.
    ///
    /// Still worth reading: nothing can exist outside the books range, so it is
    /// a valid (if loose) outer guard, and it is useful context in the log.
    /// </summary>
    public async Task<(DateOnly From, DateOnly To)?> GetBooksPeriodAsync(CancellationToken ct = default)
    {
        XDocument doc;
        try
        {
            doc = await PostAsync(TallyEnvelopes.CompanyPeriod(_settings.Company), ct);
        }
        catch (TallyException ex)
        {
            _log.LogWarning("Active period unavailable ({Msg}) — period guard inactive this run", ex.Message);
            return null;
        }

        foreach (var el in doc.Descendants("COMPANY"))
        {
            var name = TallyXml.Text(el, "NAME");
            if (!string.IsNullOrWhiteSpace(_settings.Company) && name.Length > 0 &&
                !name.Equals(_settings.Company, StringComparison.OrdinalIgnoreCase))
                continue;

            var from = ParseDate(TallyXml.Date(el, "STARTINGFROM"))
                    ?? ParseDate(TallyXml.Date(el, "BOOKSFROM"));
            var to = ParseDate(TallyXml.Date(el, "ENDINGAT"));
            if (from is { } f && to is { } t && t >= f) return (f, t);
        }
        return null;
    }

    private static DateOnly? ParseDate(string? iso) =>
        DateOnly.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    public Task<XDocument> PostAsync(string envelope, CancellationToken ct = default) =>
        PostAsync(envelope, null, null, ct);

    /// <summary>
    /// POST with retry/reconnect resilience. Voucher window extraction passes
    /// maxTimeoutRetries: 0 for multi-day windows — retrying an identical heavy
    /// request at the same size is deterministic waste; splitting converges faster.
    /// </summary>
    public async Task<XDocument> PostAsync(string envelope, TimeSpan? requestTimeout,
        int? maxTimeoutRetries, CancellationToken ct = default)
    {
        var reconnectDeadline = DateTime.UtcNow.AddMinutes(Math.Max(1, _settings.ReconnectMaxMinutes));
        var reconnectDelay = TimeSpan.FromSeconds(Math.Max(5, _settings.ReconnectRetrySeconds));
        var timeoutRetries = Math.Clamp(maxTimeoutRetries ?? TimeoutRetryBackoff.Length,
            0, TimeoutRetryBackoff.Length);
        var timeoutAttempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested(); // cancellation is never retried (§F6)
            if (_needsDrain)
                await DrainAsync(ct); // throws non-retryable TallyTimeout if Tally is still busy
            try
            {
                return await PostOnceAsync(envelope, requestTimeout, ct);
            }
            catch (TallyException tex) when (tex.Category == ErrorCategory.TallyTimeout && !tex.IsRunEnding)
            {
                if (timeoutAttempt >= timeoutRetries)
                    throw;
                DebitRunBudget(tex);

                // ±20% jitter prevents synchronized retry storms across datasets.
                var baseDelay = TimeoutRetryBackoff[timeoutAttempt++];
                var delay = baseDelay * (0.8 + Random.Shared.NextDouble() * 0.4);
                _log.LogWarning("Tally request timed out (attempt {N}): {Msg} — retrying in {Delay:F0}s",
                    timeoutAttempt, tex.Message, delay.TotalSeconds);
                await DelayAsync(delay, ct);
            }
            catch (TallyException tex) when (tex.Category is ErrorCategory.TallyNotRunning
                or ErrorCategory.TallyPortUnavailable)
            {
                if (DateTime.UtcNow >= reconnectDeadline)
                {
                    _log.LogError("Tally did not recover within {Minutes} minute(s); preserving checkpoint for resume",
                        Math.Max(1, _settings.ReconnectMaxMinutes));
                    throw;
                }
                DebitRunBudget(tex);

                timeoutAttempt = 0;
                var remaining = Math.Max(0, (int)Math.Ceiling((reconnectDeadline - DateTime.UtcNow).TotalMinutes));
                _log.LogWarning(
                    "Tally connection dropped: {Msg} — probing for recovery every {Delay}s (up to {Remaining} min remaining)",
                    tex.Message, reconnectDelay.TotalSeconds, remaining);

                // Probe-first reconnect: wait, then check the TCP port cheaply and
                // ONLY re-send the full request once Tally answers again. The old
                // behaviour re-posted the entire payload every interval, piling
                // work onto a Tally instance that was likely still busy.
                do
                {
                    await DelayAsync(reconnectDelay, ct);
                    if (await TryTcpProbeAsync(ct)) break;
                } while (DateTime.UtcNow < reconnectDeadline);
                // The listener being up does not mean Tally is idle — make the
                // next send wait for a real (cheap) answer first.
                _needsDrain = true;
            }
        }
    }

    // ── single request: gate → send → bounded read → parse ──────────────

    private async Task<XDocument> PostOnceAsync(string envelope, TimeSpan? requestTimeout,
        CancellationToken ct)
    {
        try
        {
            return await PostOnceCoreAsync(envelope, requestTimeout, ct);
        }
        finally
        {
            // Pause after success AND failure (a timed-out Tally needs the gap most).
            if (!ct.IsCancellationRequested)
                await PauseAfterRequestAsync(ct);
        }
    }

    private async Task<XDocument> PostOnceCoreAsync(string envelope, TimeSpan? requestTimeout,
        CancellationToken ct)
    {
        var budget = requestTimeout
            ?? TimeSpan.FromSeconds(Math.Max(1, _settings.RequestTimeoutSeconds));

        // In-process + cross-process gates held for the WHOLE request/response
        // lifecycle (§D9). Bounded, cancellation-aware acquisition.
        var gateWait = TimeSpan.FromSeconds(Math.Clamp(_settings.GateWaitSeconds, 5, 600));
        if (!await _localGate.WaitAsync(gateWait, ct))
            throw new TallyException(ErrorCategory.TallyBusy,
                $"Another Tally request is still in flight after waiting {gateWait.TotalSeconds:F0}s " +
                "(in-process gate). The request was NOT sent.");
        FileStream? crossLock = null;
        try
        {
            crossLock = await AcquireCrossProcessGateAsync(gateWait, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(budget);

            HttpResponseMessage? resp = null;
            byte[] body;
            string? httpCharset = null;
            try
            {
                using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(envelope));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/xml");
                using var request = new HttpRequestMessage(HttpMethod.Post, _settings.BaseUri) { Content = content };
                // Tally's HTTP server is happiest with one connection per request;
                // a lingering keep-alive socket can hold its request slot.
                request.Headers.ConnectionClose = true;
                resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                body = await ReadBoundedBodyAsync(resp, timeoutCts.Token);
                // Last-resort encoding hint, below the BOM and the XML
                // declaration (see TallyXml.Decode).
                httpCharset = resp.Content.Headers.ContentType?.CharSet;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                resp?.Dispose(); // connection not pinned while the retry loop runs
                // Tally is still working on what we just abandoned.
                _needsDrain = true;
                _lastTimedOutBudget = budget;
                throw new TallyException(ErrorCategory.TallyTimeout,
                    $"Tally request timed out after {(int)budget.TotalSeconds}s " +
                    $"({_settings.Host}:{_settings.Port}).");
            }
            catch (TallyException)
            {
                resp?.Dispose(); // e.g. TallyResponseTooLarge from the bounded read
                throw;
            }
            catch (HttpRequestException ex)
            {
                throw new TallyException(ErrorCategory.TallyNotRunning,
                    $"Cannot reach Tally at {_settings.Host}:{_settings.Port}: {ex.Message}", ex);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var code = (int)resp.StatusCode;
                    // 5xx / 503 = Tally busy or restarting → transient (reconnect path).
                    // 4xx = the request itself was rejected → permanent; retrying or
                    // "reconnecting" for 30 minutes would only hammer Tally.
                    if (code >= 500)
                        throw new TallyException(ErrorCategory.TallyPortUnavailable,
                            $"Tally returned HTTP {code} on {_settings.Host}:{_settings.Port}.");
                    throw new TallyException(ErrorCategory.TallyInvalidXml,
                        $"Tally rejected the request with HTTP {code} on {_settings.Host}:{_settings.Port} " +
                        "(not retried — check the TDL/collection or Tally build).");
                }
            }

            XDocument parsed;
            try
            {
                parsed = TallyXml.Parse(body, httpCharset);
            }
            catch (Exception ex)
            {
                var preview = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 300));
                throw new TallyException(ErrorCategory.TallyInvalidXml,
                    $"Tally response is not valid XML: {ex.Message}. Response starts with: {preview}", ex);
            }

            // A REFUSAL is not an empty result. "<RESPONSE>Unknown Request,
            // cannot be processed</RESPONSE>" arrives as HTTP 200, parses
            // cleanly and contains zero rows — so without this check every
            // extractor with an `if (rows.Count == 0) → fall back` branch treats
            // a rejected request as an empty report, silently switches code path
            // and returns a plausible number. Caught once here for every caller
            // rather than per dataset. Not retried (the refusal is
            // deterministic) and NOT run-ending: one dataset fails loudly, the
            // rest of the cycle continues.
            if (TallyXml.FindRequestError(parsed) is { } refusal)
                throw new TallyException(ErrorCategory.TallyRequestRejected,
                    $"Tally refused the request: {refusal}")
                { ResponseText = parsed.ToString(SaveOptions.None) };

            return parsed;
        }
        finally
        {
            crossLock?.Dispose();   // OS-backed: released even if this process dies
            _localGate.Release();
        }
    }

    /// <summary>Wait for Tally to finish work abandoned by a timed-out request
    /// (see class summary). Budget: twice the budget that expired, at least
    /// 60 s, at most 10 min. Does not debit the retry budget — it sends no
    /// real work. A drain that itself times out fails NON-retryably so the
    /// current run ends and Tally is left alone until the next cycle.</summary>
    private async Task DrainAsync(CancellationToken ct)
    {
        var budget = TimeSpan.FromSeconds(Math.Clamp(_lastTimedOutBudget.TotalSeconds * 2, 60, 600));
        _log.LogWarning("Waiting up to {Budget:F0}s for Tally to finish the request the agent abandoned before sending more work",
            budget.TotalSeconds);
        try
        {
            await PostOnceAsync(TallyEnvelopes.CompanyList(), budget, ct);
            _needsDrain = false;
            _log.LogInformation("Tally is responsive again — resuming");
        }
        catch (TallyException tex) when (tex.Category == ErrorCategory.TallyTimeout)
        {
            // Still busy after a generous wait: end this run cleanly. The flag
            // stays set so the NEXT cycle also drains before doing anything.
            throw new TallyException(ErrorCategory.TallyTimeout,
                $"Tally is still busy {budget.TotalSeconds:F0}s after a timed-out request — ending this " +
                "sync cycle so Tally can recover; the run resumes from its checkpoint next cycle.", tex)
            { IsRunEnding = true };
        }
    }

    /// <summary>Give the Tally UI thread a slice after every request. Applied
    /// OUTSIDE the gates so other processes are not blocked by our pause.</summary>
    private Task PauseAfterRequestAsync(CancellationToken ct) =>
        _settings.RequestPauseSeconds > 0
            ? DelayAsync(TimeSpan.FromSeconds(_settings.RequestPauseSeconds), ct)
            : Task.CompletedTask;

    /// <summary>Exclusive lock file shared by service, Manager and CLI so a
    /// diagnostics probe can never hit Tally while an extraction is in flight.
    /// Crash-safe: the OS releases the handle when the holder exits.</summary>
    private async Task<FileStream> AcquireCrossProcessGateAsync(TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(_gateLockPath, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // UnauthorizedAccessException covers the Windows delete-pending
                // window while a DeleteOnClose holder is releasing the file.
                if (DateTime.UtcNow >= deadline)
                    throw new TallyException(ErrorCategory.TallyBusy,
                        $"Another process is talking to Tally (gate busy for {wait.TotalSeconds:F0}s). " +
                        "The request was NOT sent.");
                await DelayAsync(GatePollInterval, ct);
            }
        }
    }

    /// <summary>Read the response body with a hard byte cap (§G10) so a runaway
    /// export cannot exhaust agent memory. Oversized responses fail with a
    /// NON-retryable error naming the offending size.</summary>
    private async Task<byte[]> ReadBoundedBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var capBytes = (long)Math.Clamp(_settings.MaxResponseMb, 16, 1024) * 1024 * 1024;
        if (resp.Content.Headers.ContentLength is { } len && len > capBytes)
            throw new TallyException(ErrorCategory.TallyResponseTooLarge,
                $"Tally response ({len / (1024 * 1024)} MB) exceeds the {_settings.MaxResponseMb} MB limit. " +
                "Reduce the extraction window or raise tally.maxResponseMb.");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > capBytes)
                throw new TallyException(ErrorCategory.TallyResponseTooLarge,
                    $"Tally response exceeded the {_settings.MaxResponseMb} MB limit mid-stream. " +
                    "Reduce the extraction window or raise tally.maxResponseMb.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>2.6.0: is anything listening on Tally's port? A bare connection
    /// test: it sends Tally nothing and does not use the request gate, so the
    /// Tally watch can call it every few minutes without touching Tally's UI
    /// thread.</summary>
    public Task<bool> IsListeningAsync(CancellationToken ct = default) => TryTcpProbeAsync(ct);

    private async Task<bool> TryTcpProbeAsync(CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            // Real 5s timeout via WaitAsync — deliberately NOT the injectable
            // DelayAsync: an instant test delay must not zero the probe window.
            await tcp.ConnectAsync(_settings.Host, _settings.Port, ct).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            return tcp.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private void DebitRunBudget(TallyException cause)
    {
        if (_runRetryBudget == int.MaxValue) return; // budget not armed (CLI/Manager)
        if (_runRetryBudget <= 0)
            throw new TallyException(ErrorCategory.TallyTimeout,
                "Per-run Tally retry budget exhausted — ending this sync cycle so Tally can " +
                $"recover; the run resumes from its checkpoint next cycle. Last error: {cause.Message}")
            { IsRunEnding = true };
        _runRetryBudget--;
    }

    public void Dispose()
    {
        _localGate.Dispose();
        _http.Dispose();
    }
}


