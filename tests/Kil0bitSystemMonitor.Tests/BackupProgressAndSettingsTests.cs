using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Backup;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BackupProgressAndSettingsTests : IDisposable
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private readonly string _tempRoot;

    public BackupProgressAndSettingsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaStatsBackupUiTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void settings_window_and_panel_include_time_machine_and_five_stage_progress_inspector()
    {
        XDocument panel = UiMarkup.Load(Path.Combine("Backup", "BackupSettingsPanel.xaml"));
        var names = panel.Descendants().Select(e => e.Attribute(X + "Name")?.Value).Where(n => n != null).ToHashSet();

        foreach (string required in new[]
        {
            "EnabledToggle", "VaultStatusText", "IntervalCombo", "BackUpNowButton", "PinMilestoneButton", "BrowseTimelineButton",
            "LiveProgressCard", "Stage1Pill", "Stage2Pill", "Stage3Pill", "Stage4Pill", "Stage5Pill",
            "PauseBanner", "StageProgressBar", "ChangedDataValueText", "SavingsValueText", "ChunksValueText", "ThroughputValueText",
            "ThroughputGraph", "VaultPathBox", "PassphrasePanel", "IncludeMicaStatsCheck", "RecentRunsList",
        })
        {
            Assert.Contains(required, names);
        }

        XDocument settings = UiMarkup.Load("SettingsWindow.xaml");
        Assert.Single(settings.Descendants(), e => e.Name.LocalName == "NavigationViewItem" && e.Attribute("Tag")?.Value == "Backup");
        Assert.Single(settings.Descendants(), e => e.Name.LocalName == "BackupSettingsPanel");
    }

    [Fact]
    public void backup_service_evaluates_telemetry_pause_reasons_and_resume_once_override()
    {
        bool fullscreen = false;
        bool meeting = false;
        (bool OnBattery, int Pct) battery = (false, 100);

        var config = new AppConfig
        {
            BackupVaultPath = Path.Combine(_tempRoot, "vault"),
            BackupPauseInFullscreen = true,
            BackupPauseInMeeting = true,
            BackupPauseOnLowBattery = true,
        };
        Directory.CreateDirectory(config.BackupVaultPath);

        var probes = new BackupEnvironmentProbes(
            IsFullscreenActive: () => fullscreen,
            IsMeetingActive: () => meeting,
            ReadBattery: () => battery,
            PreBackupFlush: () => { },
            MicaStatsDataDir: Path.Combine(_tempRoot, "appData"),
            DpapiKeyDir: Path.Combine(_tempRoot, "dpapi"),
            RunHistoryFilePath: Path.Combine(_tempRoot, "history", "runs.json"));

        using var service = new BackupService(config, probes);
        Assert.Equal(BackupPauseReason.None, service.EvaluatePauseReason());

        meeting = true;
        Assert.Equal(BackupPauseReason.MeetingActive, service.EvaluatePauseReason());

        meeting = false;
        fullscreen = true;
        Assert.Equal(BackupPauseReason.FullscreenApp, service.EvaluatePauseReason());

        fullscreen = false;
        battery = (true, 18);
        Assert.Equal(BackupPauseReason.LowBattery, service.EvaluatePauseReason());

        // ResumeOnce overrides automatic telemetry pauses for the active run:
        service.ResumeOnce();
        Assert.Equal(BackupPauseReason.None, service.EvaluatePauseReason());

        // Manual pause always takes precedence until explicitly unpaused:
        service.SetManualPause(true);
        Assert.Equal(BackupPauseReason.ManualPause, service.EvaluatePauseReason());
    }

    [Fact]
    public async Task backup_service_records_run_history_and_populates_panel_inspector()
    {
        string appData = Path.Combine(_tempRoot, "appdata");
        string vault = Path.Combine(_tempRoot, "vault");
        Directory.CreateDirectory(appData);
        await File.WriteAllTextAsync(Path.Combine(appData, "note.md"), "# Important Note\nLine 1\nLine 2\n");

        bool flushed = false;
        var config = new AppConfig
        {
            BackupIncludeMicaStats = true,
            BackupEnabled = true,
        };
        var probes = new BackupEnvironmentProbes(
            IsFullscreenActive: () => false,
            IsMeetingActive: () => false,
            ReadBattery: () => (false, 100),
            PreBackupFlush: () => flushed = true,
            MicaStatsDataDir: appData,
            DpapiKeyDir: Path.Combine(_tempRoot, "dpapi"),
            RunHistoryFilePath: Path.Combine(_tempRoot, "history", "runs.json"));

        using var service = new BackupService(config, probes);
        service.InitializeNewVault(vault, "strong-passphrase", kdfIterations: 10_000);
        Assert.Equal(BackupVaultState.Ready, service.GetVaultState());

        var record = await service.StartBackupAsync(pinned: true, label: "Initial");
        Assert.NotNull(record);
        Assert.True(flushed);
        Assert.Equal("Succeeded", record!.Status);
        Assert.Single(service.RecentRuns);

        UiThread.Run(() =>
        {
            var panel = new BackupSettingsPanel();
            panel.Load(service, config);
            Assert.Contains("Ready", panel.VaultStatusText.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(100.0, panel.StageProgressBar.Value);
            Assert.Single(panel.RecentRunsList.Items);
            panel.Detach();
        });
    }
}
