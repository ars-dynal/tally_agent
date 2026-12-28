using TallyAgent.Core;
using TallyAgent.Core.Configuration;
using TallyAgent.Core.Sync;

namespace TallyAgent.Service.Workers;

/// <summary>
/// SAVED SETTINGS TAKE EFFECT (2.6.0). Notices when config.json has been saved
/// (by the Manager) and applies it, see <see cref="ConfigApplier"/>:
///
///   • schedule, lookback, datasets, alerts → copied into the running service,
///     in effect within about a minute, no restart;
///   • where Tally or the cloud is, the agent's identity → the service stops
///     with a failure code and Windows starts it again (the installer sets the
///     service to restart after a failure).
///
/// Never while a sync is running: the change waits for it to finish. A saved
/// file that does not pass validation is left alone and the service keeps
/// running on the settings it has.
/// </summary>
public sealed class ConfigWatchWorker(
    AgentConfig config,
    AgentState state,
    IHostApplicationLifetime lifetime,
    ILogger<ConfigWatchWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var store = new ConfigStore();
        var seen = Stamp();
        DateTime? rejected = null;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                var stamp = Stamp();
                if (stamp is null || stamp == seen || stamp == rejected) continue;
                // Let the writer finish, and never change settings under a running sync.
                if (DateTime.UtcNow - stamp.Value < TimeSpan.FromSeconds(3)) continue;
                if (SyncIsRunning()) continue;

                AgentConfig saved;
                try { saved = store.Load(); }
                catch (Exception ex)
                {
                    rejected = stamp;
                    log.LogWarning("Saved settings were not applied, the file is not valid: {Msg}", ex.Message);
                    continue;
                }

                var diff = ConfigApplier.Compare(config, saved);
                seen = stamp;
                if (!diff.Any) continue;

                if (diff.RestartNeeded)
                {
                    log.LogWarning("Settings changed ({Changed}); {Restart} need a restart. " +
                                   "Stopping so Windows starts the service again with the new settings.",
                        string.Join(", ", diff.Changed), string.Join(", ", diff.NeedRestart));
                    Environment.ExitCode = 1;
                    lifetime.StopApplication();
                    return;
                }

                ConfigApplier.Apply(config, saved);
                state.ConfigGeneration++;
                log.LogInformation("Settings applied without a restart: {Changed}", string.Join(", ", diff.Changed));
            }
            catch (Exception ex)
            {
                log.LogWarning("Settings check skipped ({Msg})", ex.Message);
            }
        }
    }

    private static DateTime? Stamp()
    {
        try
        {
            return File.Exists(AgentInfo.ConfigPath) ? File.GetLastWriteTimeUtc(AgentInfo.ConfigPath) : null;
        }
        catch { return null; }
    }

    private bool SyncIsRunning()
    {
        if (state.CurrentOperation.StartsWith("sync", StringComparison.OrdinalIgnoreCase)) return true;
        var p = SyncProgressStore.Read();
        return p is { Status: "running" }
            && DateTime.TryParse(p.UpdatedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var updated)
            && DateTime.UtcNow - updated.ToUniversalTime() < TimeSpan.FromMinutes(10);
    }
}
