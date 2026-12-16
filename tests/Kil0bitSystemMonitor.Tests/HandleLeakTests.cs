using System;
using System.Collections.Generic;
using System.Linq;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Diagnostics;
using Kil0bitSystemMonitor.Services.Watchdog;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class HandleLeakTests
{
    private static ProcessSampler.RawProcess Proc(int pid, string name, int handles, long createTime = 1000) =>
        new(pid, ParentPid: 1, name, createTime, CpuSeconds: 5.0, Handles: handles);

    [Fact]
    public void sustained_handle_growth_triggers_leak_finding_with_rate_and_growth_metrics()
    {
        var detector = new HandleLeakDetector();
        var opts = new HandleLeakOptions(
            CriticalThreshold: 10_000,
            MinLeakHandles: 3_000,
            MinGrowth: 1_500,
            MinSamples: 6,
            MinDuration: TimeSpan.FromMinutes(3),
            MinRatePerMinute: 200d);

        var t0 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc);
        IReadOnlyList<HandleLeakFinding> last = Array.Empty<HandleLeakFinding>();

        // Steady climb from 1,500 -> 4,500 over 3.5 minutes (500 handles every 30s = 1,000/min).
        for (int i = 0; i < 7; i++)
        {
            var snap = new[]
            {
                Proc(4242, "leaky.exe", 1_500 + (i * 500)),
                Proc(1111, "steady.exe", 4_200), // High but steady — must never trigger!
            };
            last = detector.Feed(snap, t0.AddSeconds(i * 30), opts);
            if (i < 6) Assert.Empty(last);
        }

        var finding = Assert.Single(last);
        Assert.Equal(4242, finding.Identity.Pid);
        Assert.Equal("leaky.exe", finding.Name);
        Assert.Equal(HandleLeakKind.SustainedGrowth, finding.Kind);
        Assert.Equal(4_500, finding.Handles);
        Assert.Equal(3_000, finding.Growth);
        Assert.True(finding.HandlesPerMinute >= 900d);
        Assert.Contains("leaky.exe", finding.FormatSummary(), StringComparison.Ordinal);
        Assert.Single(detector.ActiveFindings);
    }

    [Fact]
    public void temporary_handle_spike_that_recovers_resets_baseline_and_does_not_alert()
    {
        var detector = new HandleLeakDetector();
        var opts = new HandleLeakOptions(
            CriticalThreshold: 10_000,
            MinLeakHandles: 3_000,
            MinGrowth: 1_500,
            MinSamples: 6,
            MinDuration: TimeSpan.FromMinutes(3),
            MinRatePerMinute: 200d);

        var t0 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc);
        int[] profile = [1_500, 2_200, 2_900, 3_600, 2_100, 2_500, 2_900, 3_200];

        for (int i = 0; i < profile.Length; i++)
        {
            var findings = detector.Feed([Proc(5001, "builder.exe", profile[i])], t0.AddSeconds(i * 30), opts);
            Assert.Empty(findings);
        }
    }

    [Fact]
    public void critical_handle_count_alerts_after_two_consecutive_scans_and_gives_system_higher_limit()
    {
        var detector = new HandleLeakDetector();
        var opts = HandleLeakOptions.FromConfig(new AppConfig { HandleLeakCriticalThreshold = 10_000 });
        var t0 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc);

        var snap = new[]
        {
            Proc(4, "System", 14_000),      // PID 4 System gets 25,000 ceiling — must NOT trigger at 14,000
            Proc(7777, "runaway.exe", 11_200),
        };

        // First scan: only 1 consecutive critical hit — wait for confirmation on scan 2.
        Assert.Empty(detector.Feed(snap, t0, opts));

        // Second consecutive scan above 10,000 -> alerts immediately!
        var alerted = detector.Feed(snap, t0.AddSeconds(30), opts);
        var finding = Assert.Single(alerted);
        Assert.Equal(7777, finding.Identity.Pid);
        Assert.Equal(HandleLeakKind.CriticalCount, finding.Kind);
        Assert.Equal(11_200, finding.Handles);
    }

    [Fact]
    public void gui_gdi_or_user_object_exhaustion_triggers_warning_near_10000_windows_quota()
    {
        var detector = new HandleLeakDetector();
        var opts = HandleLeakOptions.Defaults;
        var t0 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc);

        var snap = new[] { Proc(8888, "legacyui.exe", 1_200) };
        var alerted = detector.Feed(snap, t0, opts, guiProbe: pid => pid == 8888 ? (8_650, 420) : (0, 0));

        var finding = Assert.Single(alerted);
        Assert.Equal(HandleLeakKind.GuiObjectLimit, finding.Kind);
        Assert.Equal(8_650, finding.GdiObjects);
        Assert.Contains("GDI", finding.FormatSummary(), StringComparison.Ordinal);
    }

    [Fact]
    public void realert_cooldown_and_pid_recycling_prevent_duplicate_spam_while_detecting_new_process()
    {
        var detector = new HandleLeakDetector();
        var opts = new HandleLeakOptions(
            CriticalThreshold: 10_000,
            RealertAdditionalHandles: 5_000,
            RealertCooldown: TimeSpan.FromMinutes(15));
        var t0 = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc);

        Assert.Empty(detector.Feed([Proc(9000, "dup.exe", 11_000, createTime: 100)], t0, opts));
        Assert.Single(detector.Feed([Proc(9000, "dup.exe", 11_000, createTime: 100)], t0.AddSeconds(30), opts));

        // Still high 5 minutes later -> suppressed by cooldown & additional-handle gate.
        Assert.Empty(detector.Feed([Proc(9000, "dup.exe", 12_000, createTime: 100)], t0.AddMinutes(5), opts));

        // 20 minutes later AND grew by +6,000 more handles -> escalates again.
        Assert.Single(detector.Feed([Proc(9000, "dup.exe", 17_000, createTime: 100)], t0.AddMinutes(20), opts));

        // Recycled PID (different CreateTime) is treated as a brand new process.
        Assert.Empty(detector.Feed([Proc(9000, "newapp.exe", 10_500, createTime: 999)], t0.AddMinutes(21), opts));
        var recycled = detector.Feed([Proc(9000, "newapp.exe", 10_500, createTime: 999)], t0.AddMinutes(21.5), opts);
        Assert.Single(recycled);
        Assert.Equal("newapp.exe", recycled[0].Name);
    }

    [Fact]
    public void handle_count_alert_event_formats_detail_cleanly_and_snapshot_once_reads_real_handles()
    {
        var rule = new AlertRule("handle-leak", "Windows handle leak detected", AlertMetric.HandleCount, 10_000, true, 0, true);
        var ev = new AlertEvent(rule, 11_500, "demo.exe (PID 123): 11,500 open handles", DateTime.Now);
        Assert.Equal("demo.exe (PID 123): 11,500 open handles", ev.Message);
        Assert.Equal(" handles", rule.Unit);

        var snap = ProcessSampler.SnapshotOnce();
        Assert.NotEmpty(snap);
        int selfPid = Environment.ProcessId;
        var self = snap.FirstOrDefault(p => p.Pid == selfPid);
        Assert.Equal(selfPid, self.Pid);
        Assert.True(self.Handles > 0, $"Expected positive handle count for current test process, got {self.Handles}.");
    }
}
