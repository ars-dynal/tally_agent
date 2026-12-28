using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using TallyAgent.Core;
using TallyAgent.Core.Cloud;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Data;
using TallyAgent.Core.Diagnostics;
using TallyAgent.Core.Notifications;
using TallyAgent.Core.Sync;
using TallyAgent.Core.Tally;

namespace TallyAgent.Manager;

/// <summary>
/// The console answers, top to bottom (2.6.0):
///   1. What is true right now?     — one sentence, one colour, and what to do
///   2. Tally, next sync, last sync, cloud — four boxes
///   3. How far back is the agent really reading?
///   4. What ran, what was sent, what went wrong
///
/// Every sentence comes from StatusBoardBuilder in Core, where it is tested;
/// this file only puts the words on the screen.
///
/// The version it replaces showed "datasets 14/30" without saying which 16
/// failed, "Uploaded today: 9" without saying nine of what, and an activity id
/// like 8dc3a1ee5328 that means nothing to a person.
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _refreshTimer;
    private AgentConfig? _config;
    private AgentDatabase? _db;

    public MainWindow()
    {
        InitializeComponent();
        // THE VERSION IS ON THE WINDOW, not only in Help. On 19 Sep 2026 nobody
        // could tell from the Manager which agent was installed, and the answer
        // decided whether a purchase-line defect (fixed in 2.4.1) still applied.
        // The title bar and the banner both carry it; the installer stamps the
        // same constant, so the number can never disagree with the binaries.
        Title = $"Tally BigQuery Agent  v{AgentInfo.Version}";
        VersionText.Text = $"Version {AgentInfo.Version}";
        MachineText.Text = $"Tally BigQuery Agent · {Environment.MachineName}";
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { LoadBackend(); Refresh(); _refreshTimer.Start(); };
        Closed += (_, _) => _refreshTimer.Stop();
    }

    private void LoadBackend()
    {
        try
        {
            _config = new ConfigStore().Load();
            _db = new AgentDatabase(NullLogger<AgentDatabase>.Instance);
        }
        catch (Exception ex)
        {
            SetHealth("The settings could not be read.", ex.Message, "warn");
        }
    }

    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xA4, 0x26, 0x2C));
    private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xB7, 0x6E, 0x00));
    private static readonly Brush Busy = new SolidColorBrush(Color.FromRgb(0x00, 0x5A, 0x9E));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));

    private static Brush Tone(string tone) => tone switch
    {
        "good" => Good, "bad" => Bad, "warn" => Warn, "busy" => Busy, "muted" => Muted, _ => Ink,
    };

    /// <summary>The banner is tinted as well as worded, so "Tally is closed" is
    /// seen from across the room.</summary>
    private static Brush Tint(string tone) => new SolidColorBrush(tone switch
    {
        "good" => Color.FromRgb(0xDF, 0xF6, 0xDD),
        "bad" => Color.FromRgb(0xFD, 0xE7, 0xE9),
        "warn" => Color.FromRgb(0xFF, 0xF4, 0xCE),
        "busy" => Color.FromRgb(0xDE, 0xEC, 0xF9),
        _ => Color.FromRgb(0xF3, 0xF3, 0xF3),
    });

    private void SetHealth(string headline, string detail, string tone, string alertLine = "")
    {
        HealthText.Text = headline;
        HealthText.Foreground = tone == "good" ? Ink : Tone(tone);
        HealthDetail.Text = detail;
        HealthDetail.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AlertLine.Text = alertLine;
        AlertLine.Visibility = alertLine.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        HealthBanner.Background = Tint(tone);
        HealthBanner.BorderBrush = tone is "good" or "bad" or "warn" or "busy" ? Tone(tone) : Muted;
    }

    private static string Local(string? utc) =>
        DateTime.TryParse(utc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
            ? t.ToLocalTime().ToString("dd MMM HH:mm") : "—";

    private void Refresh()
    {
        if (_db is null) return;
        try
        {
            var runs = new RunHistoryRepository(_db);
            var progress = SyncProgressStore.Read();
            var last = runs.Latest();

            RefreshBoard(progress, last);
            RefreshLastRun(progress, last);
            RefreshDelivery(runs);
            RefreshHistory(runs);
            RefreshProblems();
            RefreshButtons();
        }
        catch (Exception ex)
        {
            SetHealth("The agent's status could not be read.", ex.Message, "warn");
        }
    }

    // ── 1–3. The sentence, the four boxes, how far back ──────────────────
    private void RefreshBoard(SyncProgressSnapshot? progress, RunRecord? last)
    {
        if (_db is null) return;
        List<SyncCheckpoint> checkpoints;
        try { checkpoints = new CheckpointRepository(_db).All(); } catch { checkpoints = []; }
        QueueStats? queue;
        try { queue = new BatchQueueRepository(_db).GetStats(); } catch { queue = null; }

        _watch = TallyWatchStore.Read();
        var board = StatusBoardBuilder.Build(_config ?? new AgentConfig(), _watch, progress, last,
            checkpoints, queue, ServiceRunning(), DateTime.Now);

        SetHealth(board.Headline, board.Detail, board.Tone, board.AlertLine);
        SetTile(TallyValue, TallyLine1, TallyLine2, board.Tally);
        SetTile(NextValue, NextLine1, NextLine2, board.NextSync);
        SetTile(LastValue, LastLine1, LastLine2, board.LastSync);
        SetTile(CloudValue, CloudLine1, CloudLine2, board.Cloud);

        CoverDaily.Text = board.CoverDaily;
        CoverYear.Text = board.CoverYear;
        CoverYear.Foreground = board.CoverYearTone == "warn" ? Warn : Ink;
        CoverMonthEnd.Text = board.CoverMonthEnd;
        CoverWarning.Text = board.CoverWarning;
        CoverWarning.Visibility = board.CoverWarning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        var admin = _config?.Notifications.AdminEmail;
        ServiceText.Text =
            (_serviceRunning switch { true => "Service running.", false => "Service STOPPED.", _ => "" }) +
            (string.IsNullOrWhiteSpace(admin) ? "" : $" Alerts go to {admin}.");
    }

    private static void SetTile(System.Windows.Controls.TextBlock value, System.Windows.Controls.TextBlock line1,
        System.Windows.Controls.TextBlock line2, StatusTile tile)
    {
        value.Text = tile.Value;
        value.Foreground = tile.Tone == "good" ? Ink : Tone(tile.Tone);
        line1.Text = tile.Line1;
        line2.Text = tile.Line2;
    }

    private TallyWatchSnapshot? _watch;
    private bool? _serviceRunning;
    private DateTime _serviceCheckedUtc = DateTime.MinValue;

    /// <summary>Is the Windows service running? Asked every ten seconds at most.
    /// Null when it cannot be told (not installed, no rights): then the screen
    /// claims nothing about the service.</summary>
    private bool? ServiceRunning()
    {
        if (DateTime.UtcNow - _serviceCheckedUtc < TimeSpan.FromSeconds(10)) return _serviceRunning;
        _serviceCheckedUtc = DateTime.UtcNow;
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(AgentInfo.ServiceName);
            _serviceRunning = sc.Status is System.ServiceProcess.ServiceControllerStatus.Running
                or System.ServiceProcess.ServiceControllerStatus.StartPending;
        }
        catch { _serviceRunning = null; }
        return _serviceRunning;
    }

    private static string Describe(string operation) => StatusBoardBuilder.Describe(operation);

    // ── 2. What did the last run do? ─────────────────────────────────────
    private void RefreshLastRun(SyncProgressSnapshot? p, RunRecord? last)
    {
        ProgressText.Text = p is { Status: "running" }
            ? $"In progress: {Describe(p.Operation)} — {p.Rows:N0} records so far."
            : "";

        if (last is null)
        {
            LastRunSummary.Text = "Nothing has run yet.";
            FailedBox.Visibility = Visibility.Collapsed;
            return;
        }

        LastRunHeading.Text = $"Last run — {last.Mode}, {last.Status}";
        var took = last.Duration is { } d ? $"{d.TotalMinutes:F0} min" : "—";
        LastRunSummary.Text =
            $"Started {Local(last.StartedUtc)}, finished {Local(last.FinishedUtc)} ({took}).  " +
            (last.WindowFrom is null ? "Masters and reports only.  "
                                     : $"Covered {last.WindowFrom} to {last.WindowTo}.  ") +
            $"{last.DatasetsSucceeded} of {last.DatasetsAttempted} datasets loaded, " +
            $"{last.RecordsQueued:N0} records queued for upload.";

        var failures = last.Failures();
        FailedGrid.ItemsSource = failures.Select(f => new { f.Dataset, f.Reason }).ToList();
        FailedBox.Visibility = failures.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoFailuresText.Visibility = failures.Count == 0 && last.Status == "success"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 3. What has been sent to the cloud? ──────────────────────────────
    private void RefreshDelivery(RunHistoryRepository runs)
    {
        DeliveryGrid.ItemsSource = runs.DeliveryByDataset().Select(d => new
        {
            d.Dataset,
            Accepted = d.Acked.ToString("N0"),
            Pending = d.Pending == 0 ? "—" : d.Pending.ToString("N0"),
            Failed = d.Failed == 0 ? "—" : d.Failed.ToString("N0"),
            LastAccepted = Local(d.LastAckUtc),
        }).ToList();
    }

    // ── 4. Run history ───────────────────────────────────────────────────
    private void RefreshHistory(RunHistoryRepository runs)
    {
        HistoryGrid.ItemsSource = runs.Recent(20).Select(r => new
        {
            Started = Local(r.StartedUtc),
            r.Mode,
            Window = r.WindowFrom is null ? "masters and reports only" : $"{r.WindowFrom} to {r.WindowTo}",
            Datasets = $"{r.DatasetsSucceeded}/{r.DatasetsAttempted}",
            Records = r.RecordsQueued.ToString("N0"),
            Duration = r.Duration is { } d ? $"{d.TotalMinutes:F0}m" : "—",
            Status = r.Status == "success" ? "completed"
                   : r.Status == "partial" ? $"incomplete ({r.Failures().Count} datasets)"
                   : r.Status,
        }).ToList();
    }

    // ── problems: one row per kind, in plain language ────────────────────
    private void RefreshProblems()
    {
        if (_db is null) return;
        var rows = new List<object>();
        var recent = 0;
        var since = DateTime.UtcNow.AddDays(-7).ToString("O");
        var dayAgo = DateTime.UtcNow.AddDays(-1);
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        // The same problem every five minutes is ONE problem: show it once, with
        // when it started, when it was last seen and how many times.
        cmd.CommandText =
            "SELECT category, MIN(ts_utc), MAX(ts_utc), COUNT(*) FROM error_log " +
            "WHERE ts_utc >= $since GROUP BY category ORDER BY MAX(ts_utc) DESC LIMIT 40";
        cmd.Parameters.AddWithValue("$since", since);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var explanation = PlainLanguage.Describe(r.GetString(0));
            var lastSeen = r.GetString(2);
            if (DateTime.TryParse(lastSeen, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                && t.ToUniversalTime() >= dayAgo) recent++;
            rows.Add(new
            {
                First = Local(r.GetString(1)), Last = Local(lastSeen), Seen = r.GetInt64(3).ToString("N0"),
                explanation.What, explanation.Action,
            });
        }
        ErrorGrid.ItemsSource = rows;
        ProblemsTab.Header = recent == 0 ? "Problems" : $"Problems ({recent} in the last day)";
    }

    private void RefreshButtons()
    {
        var lookback = _config?.Tally.IncrementalLookbackDays ?? 7;
        var from = DateTime.Today.AddDays(-lookback);
        var notReady = _config?.Notifications.TallyWatchEnabled == true && _watch is not null
                       && TallyWatchPlanner.IsNotReady(_watch.Readiness);
        SyncNowBtn.Content = notReady ? "Sync now (needs Tally)" : "Sync now";
        SyncNowBtn.ToolTip =
            $"Reads {from:dd MMM yyyy} to {DateTime.Today:dd MMM yyyy}: the last {lookback} days " +
            "plus anything missed since the last run.";
    }

    // ── actions ──────────────────────────────────────────────────────────
    private void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        var lookback = _config?.Tally.IncrementalLookbackDays ?? 7;
        var from = DateTime.Today.AddDays(-lookback);
        if (MessageBox.Show(this,
                $"Read {from:dd MMM yyyy} to {DateTime.Today:dd MMM yyyy} from Tally?\n\n" +
                "This is the routine catch-up: recent vouchers, masters and the daily reports.",
                "Sync now", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        WriteTrigger("sync-now", "Sync requested. The service starts it within a few seconds.");
    }

    private void FullResync_Click(object sender, RoutedEventArgs e)
    {
        var office = DateTime.Now.Hour is >= 9 and < 20;
        if (MessageBox.Show(this,
                "Re-read the ENTIRE history from Tally?\n\n" +
                "Reads 2019 to date — roughly 2 hours, and heavy load on Tally the whole time. " +
                "Everything already collected is re-read; nothing is deleted.\n\n" +
                (office ? "It is currently office hours. People working in Tally will feel this. " +
                          "Consider running it this evening instead.\n\n" : "") +
                "Continue?",
                "Full re-extract", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        WriteTrigger("force-full", "Re-read of all history requested. The service starts it within a few seconds.");
    }

    private void WriteTrigger(string name, string message)
    {
        try
        {
            AgentInfo.EnsureDirectories();
            File.WriteAllText(Path.Combine(AgentInfo.TriggerDir, $"{name}.trigger"),
                DateTime.UtcNow.ToString("O"));
            FooterText.Text = message;
        }
        catch (Exception ex) { FooterText.Text = $"Could not request it: {ex.Message}"; }
    }

    private async void TestTally_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        FooterText.Text = "Testing Tally…";
        try
        {
            using var client = new TallyClient(_config.Tally, NullLogger<TallyClient>.Instance);
            var probe = await client.ProbeAsync();
            FooterText.Text = probe.Ok
                ? $"Tally is open. Company: {string.Join(", ", probe.Companies)}"
                : $"{PlainLanguage.Describe(probe.Category ?? ErrorCategory.TallyNotRunning).What} " +
                  PlainLanguage.Describe(probe.Category ?? ErrorCategory.TallyNotRunning).Action;
            // Ask the service to look as well, so the box at the top is current.
            try
            {
                AgentInfo.EnsureDirectories();
                File.WriteAllText(Path.Combine(AgentInfo.TriggerDir, "check-tally.trigger"),
                    DateTime.UtcNow.ToString("O"));
            }
            catch { /* the box catches up at the next routine look */ }
        }
        catch (Exception ex) { FooterText.Text = $"Tally test failed: {ex.Message}"; }
    }

    private async void TestCloud_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        FooterText.Text = "Testing the ingestion API…";
        try
        {
            var api = new IngestionApiClient(_config, NullLogger<IngestionApiClient>.Instance);
            var ping = await api.PingAsync();
            FooterText.Text = ping.Ok
                ? $"Ingestion API reachable (server time {ping.ServerTime})."
                : "The ingestion API answered but reported a problem.";
        }
        catch (CloudApiException ex)
        {
            var p = PlainLanguage.Describe(ex.Category);
            FooterText.Text = $"{p.What} {p.Action}";
        }
        catch (Exception ex) { FooterText.Text = $"Cloud test failed: {ex.Message}"; }
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_db is null) return;
        try
        {
            var n = new BatchQueueRepository(_db).RetryAllFailed();
            FooterText.Text = n == 0 ? "Nothing was stuck." : $"{n} stuck upload(s) queued to try again.";
        }
        catch (Exception ex) { FooterText.Text = $"Retry failed: {ex.Message}"; }
    }

    private void Config_Click(object sender, RoutedEventArgs e)
    {
        if (new ConfigWindow { Owner = this }.ShowDialog() == true)
        {
            LoadBackend();
            FooterText.Text = "Settings saved. The service applies them within a minute. " +
                              "A change to where Tally or the cloud is makes the service restart itself.";
        }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreBtn;
        MoreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        MoreMenu.IsOpen = true;
    }

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AgentInfo.LogsDir) { UseShellExecute = true }); }
        catch (Exception ex) { FooterText.Text = $"Could not open the log folder: {ex.Message}"; }
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _db is null) return;
        try
        {
            var path = new DiagnosticsExporter(_config, new BatchQueueRepository(_db),
                new ErrorLogRepository(_db), new CheckpointRepository(_db)).Export();
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            FooterText.Text = $"Diagnostics written to {path}";
        }
        catch (Exception ex) { FooterText.Text = $"Diagnostics export failed: {ex.Message}"; }
    }
}
