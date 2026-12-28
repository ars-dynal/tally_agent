using TallyAgent.Core.Configuration;
using Xunit;

namespace TallyAgent.Core.Tests;

/// <summary>
/// Saved settings take effect (2.6.0). The service used to read config.json once
/// at start while the Manager said it was "restarting to pick them up".
/// </summary>
public class ConfigApplierTests
{
    private static AgentConfig Config() => new()
    {
        Tally = { Host = "127.0.0.1", Port = 9000, Company = "Dynalektric", DailySyncAt = "19:00, 21:30",
                  IncrementalLookbackDays = 30 },
        Cloud = { IngestionApiUrl = "https://example.invalid", AgentId = "TALLY-SERVER-01", CompanyId = "dynalektric" },
    };

    [Fact]
    public void NothingChanged_NothingToDo()
    {
        var d = ConfigApplier.Compare(Config(), Config());
        Assert.False(d.Any);
        Assert.False(d.RestartNeeded);
    }

    [Fact]
    public void ScheduleAndLookback_ApplyWithoutARestart()
    {
        var running = Config();
        var saved = Config();
        saved.Tally.DailySyncAt = "20:00";
        saved.Tally.IncrementalLookbackDays = 90;
        saved.Notifications.TallyAlertMinutesBefore = "45";

        var d = ConfigApplier.Compare(running, saved);
        Assert.Equal(3, d.Changed.Count);
        Assert.Contains("tally.dailySyncAt", d.Changed);
        Assert.Contains("tally.incrementalLookbackDays", d.Changed);
        Assert.Contains("notifications.tallyAlertMinutesBefore", d.Changed);
        Assert.False(d.RestartNeeded);

        var tally = running.Tally;                      // the object the service already holds
        ConfigApplier.Apply(running, saved);
        Assert.Equal("20:00", tally.DailySyncAt);
        Assert.Equal(90, tally.IncrementalLookbackDays);
        Assert.Equal("45", running.Notifications.TallyAlertMinutesBefore);
        Assert.False(ConfigApplier.Compare(running, saved).Any);
    }

    [Fact]
    public void WhereTallyAndTheCloudAre_NeedARestart()
    {
        var saved = Config();
        saved.Tally.Port = 9001;
        saved.Cloud.ApiToken = "dpapi:changed";
        saved.Tally.DailySyncAt = "20:00";
        var d = ConfigApplier.Compare(Config(), saved);
        Assert.True(d.RestartNeeded);
        Assert.Equal(new List<string> { "tally.port", "cloud.apiToken" }, d.NeedRestart.ToList());
    }

    [Fact]
    public void AChangedDatasetSwitch_IsSeen()
    {
        var saved = Config();
        saved.Tally.SnapshotDatasets = new Dictionary<string, bool> { ["trial_balance"] = false };
        var d = ConfigApplier.Compare(Config(), saved);
        Assert.Equal(new List<string> { "tally.snapshotDatasets" }, d.Changed.ToList());
        Assert.False(d.RestartNeeded);
    }

    [Fact]
    public void EveryLiveSetting_IsARealSetting()
    {
        // A typo in the list would silently turn a live setting into a restart.
        var probe = Config();
        var real = new HashSet<string>();
        foreach (var (section, o) in new (string, object)[]
                 { ("tally", probe.Tally), ("cloud", probe.Cloud),
                   ("notifications", probe.Notifications), ("advanced", probe.Advanced) })
            foreach (var p in o.GetType().GetProperties())
                if (p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                        .FirstOrDefault() is System.Text.Json.Serialization.JsonPropertyNameAttribute a)
                    real.Add($"{section}.{a.Name}");
        Assert.All(ConfigApplier.LiveSettings, name => Assert.Contains(name, real));
    }

    [Fact]
    public void TheWatchSettings_AreValidated()
    {
        var cfg = Config();
        ConfigValidator.Validate(cfg);
        cfg.Notifications.TallyAlertMinutesBefore = "an hour";
        Assert.Throws<ConfigValidationException>(() => ConfigValidator.Validate(cfg));
        cfg.Notifications.TallyAlertMinutesBefore = "";
        ConfigValidator.Validate(cfg);                  // blank = no early alerts
        cfg.Notifications.TallyCheckMinutes = 0;
        Assert.Throws<ConfigValidationException>(() => ConfigValidator.Validate(cfg));
    }
}
