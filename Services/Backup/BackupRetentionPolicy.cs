using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Kil0bitSystemMonitor.Services.Backup;

public sealed record BackupRetentionOptions(
    int HourlyHours = 24,
    int DailyDays = 30,
    int MaxWeeklySnapshots = 104)
{
    public static BackupRetentionOptions Default { get; } = new();
}

public sealed record BackupSnapshotSummary(string Id, DateTime CreatedUtc, bool Pinned);

/// <summary>
/// macOS Time Machine Grandfather-Father-Son (GFS) thinning policy:
/// <list type="bullet">
/// <item>Always keeps the newest snapshot and all <c>Pinned</c> snapshots.</item>
/// <item>Keeps 1 snapshot per hour for the last <see cref="BackupRetentionOptions.HourlyHours"/> hours.</item>
/// <item>Keeps 1 snapshot per calendar day for the last <see cref="BackupRetentionOptions.DailyDays"/> days.</item>
/// <item>Keeps 1 snapshot per ISO week for older history (up to <see cref="BackupRetentionOptions.MaxWeeklySnapshots"/>).</item>
/// </list>
/// </summary>
public static class BackupRetentionPolicy
{
    public static (IReadOnlyList<string> KeepIds, IReadOnlyList<string> ExpireIds) Evaluate(
        IReadOnlyList<BackupSnapshotSummary> snapshots,
        DateTime nowUtc,
        BackupRetentionOptions? options = null)
    {
        options ??= BackupRetentionOptions.Default;
        if (snapshots.Count == 0)
            return (Array.Empty<string>(), Array.Empty<string>());

        var ordered = snapshots
            .OrderByDescending(s => s.CreatedUtc)
            .ThenByDescending(s => s.Id, StringComparer.Ordinal)
            .ToList();

        var keep = new HashSet<string>(StringComparer.Ordinal);

        // Rule 0: Never delete the newest snapshot or any pinned snapshot.
        keep.Add(ordered[0].Id);
        foreach (var snap in ordered.Where(s => s.Pinned))
            keep.Add(snap.Id);

        DateTime hourlyCutoff = nowUtc.AddHours(-Math.Max(0, options.HourlyHours));
        DateTime dailyCutoff = nowUtc.AddDays(-Math.Max(0, options.DailyDays));

        var hourlyBuckets = new HashSet<(int Year, int Month, int Day, int Hour)>();
        var dailyBuckets = new HashSet<(int Year, int Month, int Day)>();
        var weeklyBuckets = new HashSet<(int IsoYear, int IsoWeek)>();

        foreach (var snap in ordered)
        {
            DateTime ts = snap.CreatedUtc.Kind == DateTimeKind.Utc
                ? snap.CreatedUtc
                : snap.CreatedUtc.ToUniversalTime();

            if (ts >= hourlyCutoff)
            {
                var bucket = (ts.Year, ts.Month, ts.Day, ts.Hour);
                if (hourlyBuckets.Add(bucket))
                    keep.Add(snap.Id);
            }
            else if (ts >= dailyCutoff)
            {
                var bucket = (ts.Year, ts.Month, ts.Day);
                if (dailyBuckets.Add(bucket))
                    keep.Add(snap.Id);
            }
            else if (weeklyBuckets.Count < Math.Max(0, options.MaxWeeklySnapshots))
            {
                var bucket = (ISOWeek.GetYear(ts), ISOWeek.GetWeekOfYear(ts));
                if (weeklyBuckets.Add(bucket))
                    keep.Add(snap.Id);
            }
        }

        var keepList = ordered.Where(s => keep.Contains(s.Id)).Select(s => s.Id).ToList();
        var expireList = ordered.Where(s => !keep.Contains(s.Id)).Select(s => s.Id).ToList();
        return (keepList, expireList);
    }
}
