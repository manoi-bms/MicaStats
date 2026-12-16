using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Localization;

namespace Kil0bitSystemMonitor.Services.Watchdog
{
    public enum HandleLeakKind
    {
        SustainedGrowth,
        CriticalCount,
        GuiObjectLimit,
    }

    public sealed record HandleLeakOptions(
        int CriticalThreshold = 10_000,
        int SystemCriticalThreshold = 25_000,
        int MinLeakHandles = 3_000,
        int MinGrowth = 1_500,
        int MinSamples = 6,
        TimeSpan? MinDuration = null,
        double MinRatePerMinute = 200d,
        double MinGrowingRatio = 0.65d,
        int GuiQuotaWarningThreshold = 8_000,
        int RealertAdditionalHandles = 5_000,
        TimeSpan? RealertCooldown = null)
    {
        public TimeSpan EffectiveMinDuration => MinDuration ?? TimeSpan.FromMinutes(3);
        public TimeSpan EffectiveRealertCooldown => RealertCooldown ?? TimeSpan.FromMinutes(15);

        public static HandleLeakOptions Defaults { get; } = new();

        public static HandleLeakOptions FromConfig(AppConfig config)
        {
            if (config == null) return Defaults;
            int critical = Math.Clamp(config.HandleLeakCriticalThreshold, 2_000, 200_000);
            int minGrowth = Math.Clamp(config.HandleLeakMinGrowth, 200, 50_000);
            return Defaults with
            {
                CriticalThreshold = critical,
                SystemCriticalThreshold = Math.Max(25_000, critical * 2),
                MinGrowth = minGrowth,
                MinLeakHandles = Math.Min(3_000, Math.Max(1_000, critical / 2)),
            };
        }
    }

    public sealed record HandleLeakFinding(
        ProcessIdentity Identity,
        string Name,
        int Handles,
        int BaselineHandles,
        int Growth,
        double HandlesPerMinute,
        TimeSpan ObservedSpan,
        HandleLeakKind Kind,
        int CriticalLimit,
        int GdiObjects = 0,
        int UserObjects = 0)
    {
        public string FormatSummary()
        {
            string handlesText = Handles.ToString("N0", CultureInfo.InvariantCulture);
            if (Kind == HandleLeakKind.GuiObjectLimit)
            {
                return UiText.Format(
                    "{0} (PID {1}): {2} GDI / {3} USER handles — nearing the Windows 10,000 UI limit",
                    Name,
                    Identity.Pid,
                    GdiObjects.ToString("N0", CultureInfo.InvariantCulture),
                    UserObjects.ToString("N0", CultureInfo.InvariantCulture));
            }

            if (Kind == HandleLeakKind.CriticalCount)
            {
                return UiText.Format(
                    "{0} (PID {1}): {2} open handles (exceeded limit {3})",
                    Name,
                    Identity.Pid,
                    handlesText,
                    CriticalLimit.ToString("N0", CultureInfo.InvariantCulture));
            }

            int mins = Math.Max(1, (int)Math.Round(ObservedSpan.TotalMinutes));
            int rate = Math.Max(1, (int)Math.Round(HandlesPerMinute));
            return UiText.Format(
                "{0} (PID {1}): {2} handles (+{3} in {4} min, ~{5}/min)",
                Name,
                Identity.Pid,
                handlesText,
                Growth.ToString("N0", CultureInfo.InvariantCulture),
                mins,
                rate.ToString("N0", CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Pure, clock-injected Windows handle leak detector.
    /// Tracks each process by <see cref="ProcessIdentity"/> (PID + CreateTime) so recycled PIDs
    /// never inherit history, resets baseline when a temporary spike recovers, and catches:
    /// 1) sustained monotonic kernel handle leaks,
    /// 2) runaway kernel handle counts held past the critical threshold, and
    /// 3) GDI/USER handle exhaustion approaching Windows' hard 10,000 per-process GUI limit.
    /// </summary>
    public sealed class HandleLeakDetector
    {
        private sealed class ProcessTrack
        {
            public string Name = "";
            public int BaselineHandles;
            public int LastHandles;
            public DateTime FirstSeenUtc;
            public DateTime LastSeenUtc;
            public int SampleCount;
            public int GrowthIntervals;
            public int TotalIntervals;
            public int ConsecutiveCritical;
            public DateTime? LastAlertedUtc;
            public int LastAlertedHandles;
            public int LastAlertedGuiMax;
        }

        private readonly Dictionary<ProcessIdentity, ProcessTrack> _tracks = new();
        private readonly List<HandleLeakFinding> _activeFindings = new();

        public IReadOnlyList<HandleLeakFinding> ActiveFindings => _activeFindings;

        public IReadOnlyList<HandleLeakFinding> Feed(
            IReadOnlyList<ProcessSampler.RawProcess> snapshot,
            DateTime utcNow,
            HandleLeakOptions? options = null,
            Func<int, (int Gdi, int User)>? guiProbe = null)
        {
            options ??= HandleLeakOptions.Defaults;
            if (snapshot == null || snapshot.Count == 0) return Array.Empty<HandleLeakFinding>();

            var liveIdentities = new HashSet<ProcessIdentity>(snapshot.Count);
            var newlyAlerted = new List<HandleLeakFinding>();
            var activeNow = new List<HandleLeakFinding>();

            // Only probe Win32 GDI/USER handles on the handful of heaviest processes to stay near zero cost.
            HashSet<int>? guiProbePids = null;
            if (guiProbe != null)
            {
                guiProbePids = snapshot
                    .Where(p => p.Pid > 4 && p.Handles >= 500)
                    .OrderByDescending(p => p.Handles)
                    .Take(8)
                    .Select(p => p.Pid)
                    .ToHashSet();
            }

            foreach (var proc in snapshot)
            {
                if (proc.Pid <= 0 || proc.Handles < 0) continue;

                var id = new ProcessIdentity(proc.Pid, proc.CreateTime);
                liveIdentities.Add(id);

                int effectiveCritical = proc.Pid == 4 ? options.SystemCriticalThreshold : options.CriticalThreshold;

                if (!_tracks.TryGetValue(id, out var track))
                {
                    track = new ProcessTrack
                    {
                        Name = proc.Name,
                        BaselineHandles = proc.Handles,
                        LastHandles = proc.Handles,
                        FirstSeenUtc = utcNow,
                        LastSeenUtc = utcNow,
                        SampleCount = 1,
                        ConsecutiveCritical = proc.Handles >= effectiveCritical ? 1 : 0,
                    };
                    _tracks[id] = track;
                }
                else
                {
                    track.Name = proc.Name;
                    track.LastSeenUtc = utcNow;

                    int prevGain = Math.Max(0, track.LastHandles - track.BaselineHandles);
                    int drop = track.LastHandles - proc.Handles;

                    // If the process freed handles back below baseline or dropped >= 25% of its gain,
                    // it was a transient workload burst rather than a leak — reset the baseline cleanly.
                    if (proc.Handles < track.BaselineHandles || (prevGain >= 400 && drop >= prevGain * 0.25))
                    {
                        track.BaselineHandles = proc.Handles;
                        track.FirstSeenUtc = utcNow;
                        track.SampleCount = 1;
                        track.GrowthIntervals = 0;
                        track.TotalIntervals = 0;
                    }
                    else
                    {
                        track.SampleCount++;
                        track.TotalIntervals++;
                        if (proc.Handles > track.LastHandles)
                            track.GrowthIntervals++;
                    }

                    track.LastHandles = proc.Handles;
                    track.ConsecutiveCritical = proc.Handles >= effectiveCritical ? track.ConsecutiveCritical + 1 : 0;
                }

                int gdi = 0, user = 0;
                if (guiProbe != null && guiProbePids != null && guiProbePids.Contains(proc.Pid))
                {
                    try { (gdi, user) = guiProbe(proc.Pid); }
                    catch { gdi = 0; user = 0; }
                }

                int growth = Math.Max(0, proc.Handles - track.BaselineHandles);
                TimeSpan elapsed = utcNow - track.FirstSeenUtc;
                double elapsedMinutes = elapsed.TotalMinutes;
                double ratePerMin = elapsedMinutes > 0.05 ? growth / elapsedMinutes : 0d;
                double growingRatio = track.TotalIntervals > 0 ? (double)track.GrowthIntervals / track.TotalIntervals : 0d;

                HandleLeakKind? detectedKind = null;
                if (gdi >= options.GuiQuotaWarningThreshold || user >= options.GuiQuotaWarningThreshold)
                {
                    detectedKind = HandleLeakKind.GuiObjectLimit;
                }
                else if (track.ConsecutiveCritical >= 2)
                {
                    detectedKind = HandleLeakKind.CriticalCount;
                }
                else if (track.SampleCount >= options.MinSamples &&
                         elapsed >= options.EffectiveMinDuration &&
                         proc.Handles >= options.MinLeakHandles &&
                         growth >= options.MinGrowth &&
                         ratePerMin >= options.MinRatePerMinute &&
                         growingRatio >= options.MinGrowingRatio)
                {
                    detectedKind = HandleLeakKind.SustainedGrowth;
                }

                if (detectedKind is not { } kind)
                    continue;

                var finding = new HandleLeakFinding(
                    Identity: id,
                    Name: proc.Name,
                    Handles: proc.Handles,
                    BaselineHandles: track.BaselineHandles,
                    Growth: growth,
                    HandlesPerMinute: ratePerMin,
                    ObservedSpan: elapsed,
                    Kind: kind,
                    CriticalLimit: effectiveCritical,
                    GdiObjects: gdi,
                    UserObjects: user);

                activeNow.Add(finding);

                if (ShouldAlert(track, finding, utcNow, options))
                {
                    track.LastAlertedUtc = utcNow;
                    track.LastAlertedHandles = proc.Handles;
                    track.LastAlertedGuiMax = Math.Max(gdi, user);
                    newlyAlerted.Add(finding);
                }
            }

            // Prune exited processes so tracking memory stays strictly proportional to live processes.
            List<ProcessIdentity>? dead = null;
            foreach (var key in _tracks.Keys)
            {
                if (!liveIdentities.Contains(key))
                    (dead ??= new List<ProcessIdentity>()).Add(key);
            }
            if (dead != null)
            {
                foreach (var key in dead) _tracks.Remove(key);
            }

            _activeFindings.Clear();
            _activeFindings.AddRange(activeNow.OrderByDescending(f => f.Handles));
            return newlyAlerted;
        }

        public void Reset()
        {
            _tracks.Clear();
            _activeFindings.Clear();
        }

        private static bool ShouldAlert(
            ProcessTrack track,
            HandleLeakFinding finding,
            DateTime utcNow,
            HandleLeakOptions options)
        {
            if (track.LastAlertedUtc == null)
                return true;

            if (utcNow - track.LastAlertedUtc.Value < options.EffectiveRealertCooldown)
                return false;

            if (finding.Kind == HandleLeakKind.GuiObjectLimit)
            {
                int guiMax = Math.Max(finding.GdiObjects, finding.UserObjects);
                return guiMax >= track.LastAlertedGuiMax + 500 || guiMax >= 9_200;
            }

            return finding.Handles >= track.LastAlertedHandles + options.RealertAdditionalHandles;
        }
    }
}
