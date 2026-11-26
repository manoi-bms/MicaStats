using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Backup;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class UiResponsivenessTests : IDisposable
{
    private readonly string _tempRoot;

    public UiResponsivenessTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaUiResp-" + Guid.NewGuid().ToString("N"));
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
    public void metrics_history_coalesces_burst_of_background_samples_into_single_ui_update_without_dropping_series_data()
    {
        using var history = new MetricsHistory(capacity: 16);
        var postedActions = new List<Action>();
        int updatedEvents = 0;
        history.Updated += () => updatedEvents++;

        float[] burstCpu = [20f, 40f, 60f, 80f, 99f];
        foreach (float cpu in burstCpu)
        {
            history.EnqueueForUi(
                new SystemMetrics { CpuUsage = cpu, RamPercent = 50f },
                action => postedActions.Add(action));
        }

        // Five background ticks while the UI thread is busy must queue only ONE UI callback.
        Assert.Single(postedActions);
        Assert.Equal(0, updatedEvents);

        postedActions[0]();

        // Draining once records all five samples into the ring buffer and fires Updated once.
        Assert.Equal(1, updatedEvents);
        Assert.Equal(5, history.Cpu.Count);
        Assert.Equal(20f, history.Cpu[0]);
        Assert.Equal(99f, history.Cpu[4]);
        Assert.Equal(99f, history.Latest.CpuUsage);

        // Subsequent bursts schedule one fresh callback after the previous drain completed.
        history.EnqueueForUi(new SystemMetrics { CpuUsage = 55f }, action => postedActions.Add(action));
        history.EnqueueForUi(new SystemMetrics { CpuUsage = 65f }, action => postedActions.Add(action));
        Assert.Equal(2, postedActions.Count);

        postedActions[1]();
        Assert.Equal(2, updatedEvents);
        Assert.Equal(7, history.Cpu.Count);
        Assert.Equal(65f, history.Latest.CpuUsage);
    }

    [Fact]
    public void metrics_history_background_priority_yields_to_input_priority_on_wpf_dispatcher() => UiThread.Run(() =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var executionOrder = new List<string>();
        using var history = new MetricsHistory(capacity: 16);
        history.Updated += () => executionOrder.Add("telemetry");

        // Enqueue telemetry FIRST at Background priority (4), then mouse/keyboard input at Input priority (5).
        history.EnqueueForUi(
            new SystemMetrics { CpuUsage = 98f },
            action => dispatcher.BeginInvoke(DispatcherPriority.Background, action));

        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => executionOrder.Add("input")));
        dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);

        Assert.Equal(["input", "telemetry"], executionOrder);
    });

    [Fact]
    public async Task backup_service_exposes_lock_free_cached_overdue_flag_and_updates_when_refreshed()
    {
        string sourceDir = Path.Combine(_tempRoot, "source");
        string vaultDir = Path.Combine(_tempRoot, "vault");
        string dpapiDir = Path.Combine(_tempRoot, "dpapi");
        string micaDir = Path.Combine(_tempRoot, "micastats");
        string historyFile = Path.Combine(_tempRoot, "runs.json");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(micaDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "note.txt"), "hello world");

        var probes = new BackupEnvironmentProbes(
            IsFullscreenActive: () => false,
            IsMeetingActive: () => false,
            ReadBattery: () => (false, 100),
            PreBackupFlush: () => { },
            MicaStatsDataDir: micaDir,
            DpapiKeyDir: dpapiDir,
            RunHistoryFilePath: historyFile);

        var cfg = new AppConfig
        {
            BackupEnabled = true,
            BackupVaultPath = vaultDir,
            BackupIntervalMinutes = 60,
            BackupIncludeMicaStats = false,
            BackupIncludeDocuments = false,
            BackupIncludeDesktop = false,
            BackupIncludePictures = false,
            BackupCustomFolders = [sourceDir],
        };

        using (var svc = new BackupService(cfg, probes))
        {
            svc.InitializeNewVault(vaultDir, "responsiveness-pass");
            var run = await svc.StartBackupAsync();
            Assert.NotNull(run?.SnapshotId);
            Assert.False(svc.IsBackupOverdueCached);
        }

        // Age the recorded run beyond the 24-hour overdue threshold and verify cached state loads cleanly.
        var savedRuns = JsonSerializer.Deserialize<List<BackupRunRecord>>(await File.ReadAllTextAsync(historyFile))!;
        Assert.NotEmpty(savedRuns);
        var aged = savedRuns[0] with
        {
            StartedUtc = DateTime.UtcNow.AddDays(-3).AddMinutes(-1),
            FinishedUtc = DateTime.UtcNow.AddDays(-3),
        };
        await File.WriteAllTextAsync(historyFile, JsonSerializer.Serialize(new List<BackupRunRecord> { aged }));

        using var reopened = new BackupService(cfg, probes);
        Assert.True(reopened.IsBackupOverdueCached);

        cfg.BackupEnabled = false;
        reopened.RefreshCachedHealth(notifyIfChanged: false);
        Assert.False(reopened.IsBackupOverdueCached);
    }

    [Fact]
    public void hidden_backup_settings_panel_defers_background_service_refreshes_until_shown() => UiThread.Run(() =>
    {
        string vaultDir = Path.Combine(_tempRoot, "panel-vault");
        string dpapiDir = Path.Combine(_tempRoot, "panel-dpapi");
        string micaDir = Path.Combine(_tempRoot, "panel-mica");
        string historyFile = Path.Combine(_tempRoot, "panel-runs.json");
        string customFolder = Path.Combine(_tempRoot, "custom-a");
        Directory.CreateDirectory(micaDir);
        Directory.CreateDirectory(customFolder);

        var probes = new BackupEnvironmentProbes(
            IsFullscreenActive: () => false,
            IsMeetingActive: () => false,
            ReadBattery: () => (false, 100),
            PreBackupFlush: () => { },
            MicaStatsDataDir: micaDir,
            DpapiKeyDir: dpapiDir,
            RunHistoryFilePath: historyFile);

        var cfg = new AppConfig { BackupVaultPath = vaultDir };
        using var svc = new BackupService(cfg, probes);

        var host = new Grid();
        var panel = new BackupSettingsPanel { Visibility = Visibility.Collapsed };
        host.Children.Add(panel);

        panel.Load(svc, cfg);
        Assert.Empty(panel.CustomFoldersList.Items);

        // Mutate config and fire background Changed events while the panel is hosted & hidden.
        cfg.BackupCustomFolders = [customFolder];
        svc.SetManualPause(true);

        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);

        // Hidden tab skipped rebuilding visual items during background notification.
        Assert.Empty(panel.CustomFoldersList.Items);

        // Explicit Refresh (e.g. when switching to the Time Machine tab) catches up immediately.
        panel.Refresh();
        Assert.Single(panel.CustomFoldersList.Items);
    });
}
