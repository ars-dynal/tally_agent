using Microsoft.Extensions.Logging;
using TallyAgent.Core.Sync;

namespace TallyAgent.Core.Notifications;

/// <summary>
/// Sends the three Tally-watch messages (2.6.0): "Tally is closed, the sync is
/// at risk", "Tally is back" and "the sync was missed".
///
/// All three go out AT ONCE: the whole point is to reach somebody while there is
/// still time to open Tally, so none of them waits for the hourly summary. They
/// use the channels that already exist: the cloud alert mail, the webhooks, and
/// direct e-mail where SMTP is set up on this machine.
/// </summary>
public sealed class TallyWatchNotifier(ErrorReporter errors, RunAlerter alerter, ILogger<TallyWatchNotifier> log)
{
    public async Task ClosedAsync(WatchMessage m, string key, CancellationToken ct = default)
    {
        log.LogWarning("{Title}", m.Title);
        await errors.ReportAsync(ErrorCategory.TallyClosedBeforeSync, ErrorSeverity.Critical, m.Body,
            operation: "tally-watch", dataset: key, ct: ct, alertTitle: m.Title);
        await alerter.MailAsync(m.Title, m.Body, ct);
    }

    public async Task MissedAsync(WatchMessage m, string key, CancellationToken ct = default)
    {
        log.LogError("{Title}", m.Title);
        await errors.ReportAsync(ErrorCategory.SyncMissedTallyClosed, ErrorSeverity.Critical, m.Body,
            operation: "tally-watch", dataset: key, ct: ct, alertTitle: m.Title);
        await alerter.MailAsync(m.Title, m.Body, ct);
    }

    public async Task BackAsync(WatchMessage m, string key, CancellationToken ct = default)
    {
        log.LogInformation("{Title}", m.Title);
        await errors.SendNoticeAsync("TallyBack", m.Title, m.Body, key, ct);
        await alerter.MailAsync(m.Title, m.Body, ct);
    }
}
