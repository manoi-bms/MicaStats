using System;
using System.IO;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.StackChan;

namespace Kil0bitSystemMonitor;

/// <summary>Wires the Time Machine backup service and timeline browser into the application lifecycle.</summary>
public partial class App
{
    public static BackupService? Backup { get; private set; }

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
            service.StartScheduler();
            Backup = service;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Could not start Time Machine backup service", ex);
        }
    }

    private static void StopBackup()
    {
        try
        {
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
