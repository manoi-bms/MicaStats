using System;
using System.IO;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.Diagnostics;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Services.StackChan;

namespace Kil0bitSystemMonitor;

/// <summary>Wires the Time Machine backup service, health alerts, and timeline browser into the application lifecycle.</summary>
public partial class App
{
    public static BackupService? Backup { get; private set; }
    public static BareMetalBackupService? BareMetal { get; private set; }

    private static int s_lastAlertedCorruptedChunks;
    private static bool s_alertedOverdueEpisode;
    private static int s_healthAlertQueued;

    private void StartBackup(ConfigService config)
    {
        try
        {
            var probes = new BackupEnvironmentProbes(
                IsFullscreenActive: () => m_overlay?.IsFullscreenActive == true,
                IsMeetingActive: () => CompanionActivity.IsActive(StackChanActivity.Meeting),
                ReadBattery: () =>
                {
                    if (m_history?.Latest is { HasBattery: true } m)
                        return (!m.BatteryOnAc && !m.BatteryCharging, m.BatteryPercent);
                    return (false, 100);
                },
                PreBackupFlush: () =>
                {
                    try { FlushPad(); } catch { }
                    try { config.SaveConfig(); } catch { }
                },
                MicaStatsDataDir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicaStats"),
                DpapiKeyDir: BackupVaultKeys.DefaultDpapiDirectory,
                RunHistoryFilePath: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicaStats", "BackupHistory", "runs.json"));

            var service = new BackupService(config.Config, probes);
            service.Changed += () =>
            {
                if (System.Threading.Interlocked.CompareExchange(ref s_healthAlertQueued, 1, 0) != 0)
                    return;
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        System.Threading.Interlocked.Exchange(ref s_healthAlertQueued, 0);
                        EvaluateBackupHealthAlerts(service, config.Config);
                    }));
            };
            service.StartScheduler();
            Backup = service;
            BareMetal = new BareMetalBackupService();
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Could not start Time Machine backup service", ex);
        }
    }

    private static void EvaluateBackupHealthAlerts(BackupService service, AppConfig config)
    {
        try
        {
            bool overdue = service.IsBackupOverdueCached;
            if (!overdue)
                s_alertedOverdueEpisode = false;

            int corrupted = service.LastScrubCorruptedChunks;
            if (corrupted == 0)
                s_lastAlertedCorruptedChunks = 0;

            if (!config.AlertsEnabled)
                return;

            if (corrupted > 0 && corrupted != s_lastAlertedCorruptedChunks)
            {
                s_lastAlertedCorruptedChunks = corrupted;
                var rule = new AlertRule(
                    "backup-integrity",
                    UiText.Tr("Time Machine vault integrity warning"),
                    AlertMetric.CpuUsage,
                    0, true, 0, true);
                string detail = UiText.Format("Warning: {0} corrupted chunks detected in your backup vault.", corrupted);
                AlertToastWindow.ShowFor(
                    new AlertEvent(rule, corrupted, detail, DateTime.Now),
                    () => ShowSettingsSection("Backup"));
                return;
            }

            if (overdue && !s_alertedOverdueEpisode)
            {
                s_alertedOverdueEpisode = true;
                var rule = new AlertRule(
                    "backup-overdue",
                    UiText.Tr("Time Machine backup is overdue"),
                    AlertMetric.CpuUsage,
                    0, true, 0, true);
                string detail = UiText.Tr("Backup is overdue — check your vault drive or run Back up now.");
                AlertToastWindow.ShowFor(
                    new AlertEvent(rule, 0, detail, DateTime.Now),
                    () => ShowSettingsSection("Backup"));
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Evaluating Time Machine health alert failed", ex);
        }
    }

    private static void StopBackup()
    {
        try
        {
            BareMetal?.Dispose();
            BareMetal = null;
            Backup?.Dispose();
            Backup = null;
        }
        catch { }
    }

    public static void OpenBackupTimeline()
    {
        try
        {
            BackupTimelineWindow.ShowTimeline(Backup);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Could not open Time Machine browser", ex);
        }
    }
}
