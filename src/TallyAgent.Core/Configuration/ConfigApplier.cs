using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TallyAgent.Core.Configuration;

/// <summary>
/// SAVED SETTINGS TAKE EFFECT (2.6.0). Before this the service read config.json
/// once, at start. The Manager said "the service is restarting to pick them up"
/// and nothing restarted, so a changed schedule or lookback silently waited for
/// the next reboot.
///
/// Now the service notices a saved file. Settings that are read each time they
/// are used (schedule, lookback, which datasets, alerts) are copied into the
/// running configuration and apply at once. Settings that were wired in when the
/// service started (where Tally is, where the cloud is, who the agent is) need a
/// restart, and the service restarts itself for those.
/// </summary>
public static class ConfigApplier
{
    /// <summary>Settings that can change under a running service. Everything
    /// NOT listed here needs a restart, so a setting added later is safe by
    /// default.</summary>
    private static readonly HashSet<string> Live = new(StringComparer.Ordinal)
    {
        // when and how far back
        "tally.syncFrequencyMinutes", "tally.dailySyncAt", "tally.incrementalLookbackDays",
        "tally.coverPreviousMonthUntilDay", "tally.extractionStartDate", "tally.extractionEndDate",
        "tally.fullSyncChunkDays",
        // night steps
        "tally.monthEndSnapshotEnabled", "tally.monthEndHourLocal", "tally.monthEndLatestHourLocal",
        "tally.monthEndRefreshUntilDay", "tally.monthEndRecheckDays", "tally.monthEndBackfillFrom",
        "tally.monthEndPauseSeconds", "tally.monthEndMaxPerNight",
        "tally.fullYearRefreshEnabled", "tally.fullYearRefreshMaxDays",
        // what is read
        "tally.snapshotHourLocal", "tally.snapshotEveryCycle", "tally.enableSnapshots",
        "tally.snapshotDatasets", "tally.emitLegacyVouchersDataset", "tally.enableMasters",
        "tally.enableVouchers", "tally.enableInventory", "tally.enableGst", "tally.enableCostCentres",
        // who is told, and the Tally watch
        "notifications.adminEmail", "notifications.enableEmailAlerts", "notifications.errorWebhookUrl",
        "notifications.googleChatWebhookUrl", "notifications.slackWebhookUrl",
        "notifications.criticalAlertCooldownMinutes", "notifications.stalledAfterMinutes",
        "notifications.smtpHost", "notifications.smtpPort", "notifications.smtpUser",
        "notifications.smtpPassword", "notifications.smtpFrom", "notifications.smtpUseTls",
        "notifications.tallyWatchEnabled", "notifications.tallyCheckMinutes",
        "notifications.tallyAlertMinutesBefore", "notifications.missedSyncRetryMinutes",
        "notifications.missedSyncRetryWindowMinutes",
    };

    internal static IReadOnlyCollection<string> LiveSettings => Live;

    /// <summary>What a saved file changes.</summary>
    /// <param name="Changed">Every setting whose value differs, as "section.name".</param>
    /// <param name="NeedRestart">The subset that only a restart can apply.</param>
    public sealed record Difference(IReadOnlyList<string> Changed, IReadOnlyList<string> NeedRestart)
    {
        public bool Any => Changed.Count > 0;
        public bool RestartNeeded => NeedRestart.Count > 0;
    }

    public static Difference Compare(AgentConfig running, AgentConfig saved)
    {
        var changed = new List<string>();
        foreach (var (section, a, b) in Sections(running, saved))
            foreach (var p in Settable(a.GetType()))
                if (JsonSerializer.Serialize(p.GetValue(a)) != JsonSerializer.Serialize(p.GetValue(b)))
                    changed.Add($"{section}.{JsonName(p)}");
        if (running.SchemaVersion != saved.SchemaVersion) changed.Add("schemaVersion");
        return new Difference(changed, changed.Where(c => !Live.Contains(c)).ToList());
    }

    /// <summary>Copy every saved value into the RUNNING configuration object, the
    /// one every part of the service already holds. Call only when
    /// <see cref="Difference.RestartNeeded"/> is false and no sync is running.</summary>
    public static void Apply(AgentConfig running, AgentConfig saved)
    {
        foreach (var (_, a, b) in Sections(running, saved))
            foreach (var p in Settable(a.GetType()))
                p.SetValue(a, p.GetValue(b));
    }

    private static IEnumerable<(string Section, object Running, object Saved)> Sections(
        AgentConfig running, AgentConfig saved)
    {
        yield return ("tally", running.Tally, saved.Tally);
        yield return ("cloud", running.Cloud, saved.Cloud);
        yield return ("notifications", running.Notifications, saved.Notifications);
        yield return ("advanced", running.Advanced, saved.Advanced);
    }

    private static IEnumerable<PropertyInfo> Settable(Type t) =>
        t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
                        && p.GetCustomAttribute<JsonIgnoreAttribute>() is null);

    private static string JsonName(PropertyInfo p) =>
        p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name;
}
