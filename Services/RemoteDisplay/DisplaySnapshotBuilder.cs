using System;
using System.Collections.Generic;
using System.Linq;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Diagnostics;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>Turns one telemetry tick into the snapshot a display device shows.</summary>
/// <param name="cpuName">The processor's name for the device's header; empty leaves it out.</param>
/// <param name="uptime">How long Windows has been running; null leaves it out.</param>
public sealed class DisplaySnapshotBuilder(Func<string>? cpuName = null, Func<TimeSpan>? uptime = null)
{
    private const double Gb = 1024d * 1024 * 1024;

    /// <param name="gpuName">The monitored adapter's display name; empty when unknown.</param>
    public DisplaySnapshot Build(SystemMetrics m, IReadOnlyList<AlertRule> rules, string gpuName, DateTimeOffset? at = null)
    {
        // The busiest of the disks telemetry already filtered to the owner's selection.
        DiskMetric? disk = m.Disks.Where(d => d.TotalBytes > 0).OrderByDescending(d => d.ActivityPercent).FirstOrDefault();
        var cores = m.CoreUsage.Length == 0 ? null : m.CoreUsage.Select(c => float.IsFinite(c) ? Math.Round(c) : 0).ToArray();
        var snapshot = new DisplaySnapshot(
            (at ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            new DisplayCpu(Round(m.CpuUsage), m.CpuFrequencyGhz > 0 ? Math.Round(m.CpuFrequencyGhz, 2) : null, Known(m.CpuTemperature),
                Known(m.CpuSystem), cores, cpuName?.Invoke() is { Length: > 0 } name ? name : null),
            new DisplayGpu(Round(m.GpuUsage), Known(m.GpuTemperature), m.GpuVramUsedBytes > 0 ? Math.Round(m.GpuVramUsedBytes / Gb, 2) : null, gpuName ?? ""),
            new DisplayRam(Round(m.RamPercent), Math.Round(m.RamUsedBytes / Gb, 2), Math.Round(m.RamTotalBytes / Gb, 2),
                m.CommitPercent > 0 && float.IsFinite(m.CommitPercent) ? Math.Round(m.CommitPercent, 1) : null,
                m.CachedBytes > 0 ? Math.Round(m.CachedBytes / Gb, 1) : null),
            new DisplayNet(Math.Round(m.NetDownKbps * 1024d), Math.Round(m.NetUpKbps * 1024d), m.NetAdapterName ?? ""),
            disk == null ? null : new DisplayDisk(disk.Name, Round(disk.ActivityPercent), Math.Round(disk.FreeBytes / Gb, 1)),
            m.HasBattery ? new DisplayBattery(m.BatteryPercent, m.BatteryCharging, m.BatteryMinutesLeft >= 0 ? m.BatteryMinutesLeft : null) : null,
            m.Sensors.Where(s => double.IsFinite(s.Value)).Select(s => new DisplaySensor(s.Label, Math.Round(s.Value, 1), s.Unit)).ToArray(),
            Hot(m, disk, rules),
            uptime == null ? null : (long)uptime().TotalSeconds);
        return snapshot;
    }

    /// <summary>Tiles whose enabled alert rule is currently crossed; the phone shows them amber.</summary>
    private static string[] Hot(SystemMetrics m, DiskMetric? disk, IReadOnlyList<AlertRule> rules)
    {
        var hot = new List<string>();
        foreach (var rule in rules.Where(r => r.Enabled))
        {
            (string Tile, double? Value) reading = rule.Metric switch
            {
                AlertMetric.CpuUsage => ("cpu", m.CpuUsage),
                AlertMetric.CpuTemperature => ("cpu", m.CpuTemperature >= 0 ? m.CpuTemperature : null),
                AlertMetric.GpuUsage => ("gpu", m.GpuUsage),
                AlertMetric.MemoryUsed => ("ram", m.RamPercent),
                AlertMetric.DiskSpaceFree => ("disk", disk == null ? null : disk.FreeBytes / Gb),
                AlertMetric.BatteryCharge => ("battery", m.HasBattery ? m.BatteryPercent : null),
                AlertMetric.BatteryHealth => ("battery", m.BatteryHealthPercent >= 0 ? m.BatteryHealthPercent : null),
                _ => ("", null),
            };
            if (reading.Value is not { } value || !double.IsFinite(value) || reading.Tile.Length == 0) continue;
            bool crossed = rule.Above ? value >= rule.Threshold : value <= rule.Threshold;
            if (crossed && !hot.Contains(reading.Tile)) hot.Add(reading.Tile);
        }
        return hot.ToArray();
    }

    private static double Round(float value) => float.IsFinite(value) ? Math.Round(value, 1) : 0;

    private static double? Known(float value) => float.IsFinite(value) && value >= 0 ? Math.Round(value, 1) : null;
}
