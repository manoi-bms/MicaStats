using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai.Tools;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Read-only Time Machine inspection tools for Ask MicaStats and MCP (<c>get_backup_status</c>
/// and <c>search_backup_history</c>), gated by explicit <c>AiBackupInAsk</c> / <c>AiBackupInMcp</c> switches.
/// </summary>
public sealed class BackupAiTools
{
    public const string OffMessage =
        "Time Machine backup access is turned off. Turn it on in Settings > Time Machine to let AI or MCP inspect backup status and file history.";

    private readonly Func<BackupService?> _serviceProvider;
    private readonly Func<AppConfig?> _configProvider;

    public BackupAiTools(Func<BackupService?> serviceProvider, Func<AppConfig?> configProvider)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public JsonNode GetStatus()
    {
        var service = _serviceProvider();
        var cfg = _configProvider();
        if (service == null || cfg == null)
            return ToolJson.Error(OfflineMicaData.NotRunningMessage);

        BackupVaultState state = service.GetVaultState();
        var progress = service.CurrentProgress;
        var snapshots = state == BackupVaultState.Ready
            ? service.ListSnapshots(forceReload: false)
            : Array.Empty<BackupSnapshot>();
        var latest = snapshots.FirstOrDefault();
        var oldest = snapshots.LastOrDefault();

        var recentRunsJson = new JsonArray();
        foreach (var run in service.RecentRuns.Take(8))
        {
            double savedPct = run.BytesProcessed > 0
                ? Math.Round(Math.Clamp(1.0 - (double)run.VaultBytesWritten / run.BytesProcessed, 0.0, 1.0) * 100.0, 1)
                : 0.0;

            recentRunsJson.Add(new JsonObject
            {
                ["startedUtc"] = IsoUtc(run.StartedUtc),
                ["finishedUtc"] = IsoUtc(run.FinishedUtc),
                ["status"] = run.Status,
                ["snapshotId"] = run.SnapshotId,
                ["filesScanned"] = run.FilesScanned,
                ["filesChanged"] = run.FilesChanged,
                ["bytesProcessed"] = run.BytesProcessed,
                ["vaultBytesWritten"] = run.VaultBytesWritten,
                ["spaceSavedPercent"] = savedPct,
                ["skippedCount"] = run.Skipped?.Count ?? 0,
            });
        }

        return new JsonObject
        {
            ["vaultState"] = state.ToString(),
            ["scheduledBackupsEnabled"] = cfg.BackupEnabled,
            ["intervalMinutes"] = cfg.BackupIntervalMinutes,
            ["isOverdue"] = service.IsBackupOverdue(),
            ["isRunning"] = progress.IsActive,
            ["currentStage"] = progress.Stage.ToString(),
            ["pauseReason"] = progress.PauseReason.ToString(),
            ["snapshotCount"] = snapshots.Count,
            ["latestSnapshotUtc"] = latest != null ? IsoUtc(latest.CreatedUtc) : null,
            ["oldestSnapshotUtc"] = oldest != null ? IsoUtc(oldest.CreatedUtc) : null,
            ["protectedFiles"] = latest?.TotalFiles ?? 0,
            ["protectedBytes"] = latest?.TotalBytes ?? 0L,
            ["lastScrubCorruptedChunks"] = service.LastScrubCorruptedChunks,
            ["offsiteS3Enabled"] = cfg.BackupOffsiteEnabled,
            ["offsiteStatus"] = string.IsNullOrEmpty(service.OffsiteStatusText) ? null : service.OffsiteStatusText,
            ["recentRuns"] = recentRunsJson,
        };
    }

    public JsonNode SearchHistory(JsonObject? args)
    {
        var service = _serviceProvider();
        if (service == null)
            return ToolJson.Error(OfflineMicaData.NotRunningMessage);

        string query = (args?["query"]?.GetValue<string>() ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(query))
            return ToolJson.Error("Provide a non-empty 'query' filename or relative path substring to search.");

        int limit = 15;
        if (args?["limit"] is JsonValue limVal && limVal.TryGetValue(out int parsedLim))
            limit = Math.Clamp(parsedLim, 1, 30);

        if (service.GetVaultState() != BackupVaultState.Ready)
            return ToolJson.Error($"Backup vault is currently {service.GetVaultState()}; unlock or connect it first.");

        var snapshots = service.ListSnapshots(forceReload: false);
        if (snapshots.Count == 0)
        {
            return new JsonObject
            {
                ["query"] = query,
                ["snapshotCount"] = 0,
                ["matches"] = new JsonArray(),
            };
        }

        // Build lookup maps per snapshot for change-status classification.
        var maps = new List<Dictionary<(string SourceId, string RelPath), BackupFileEntry>>(snapshots.Count);
        foreach (var snap in snapshots)
        {
            var dict = new Dictionary<(string, string), BackupFileEntry>(snap.Files.Count);
            foreach (var f in snap.Files)
                dict[(f.SourceId, f.RelativePath.ToLowerInvariant())] = f;
            maps.Add(dict);
        }

        var matches = new JsonArray();
        bool truncated = false;

        for (int i = 0; i < snapshots.Count && !truncated; i++)
        {
            var snap = snapshots[i];
            var newerMap = i > 0 ? maps[i - 1] : null;
            var newestMap = maps[0];
            var olderMap = i + 1 < snapshots.Count ? maps[i + 1] : null;

            foreach (var entry in snap.Files)
            {
                if (!entry.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (matches.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                var key = (entry.SourceId, entry.RelativePath.ToLowerInvariant());
                string changeStatus;
                if ((newerMap != null && !newerMap.ContainsKey(key)) ||
                    (i > 0 && !newestMap.ContainsKey(key)))
                {
                    changeStatus = "DeletedLater";
                }
                else if (olderMap == null || !olderMap.TryGetValue(key, out var prevEntry))
                {
                    changeStatus = "Added";
                }
                else if (!SameChunks(entry, prevEntry))
                {
                    changeStatus = "Modified";
                }
                else
                {
                    changeStatus = "Unchanged";
                }

                string sourceLabel = snap.Sources.FirstOrDefault(s => string.Equals(s.Id, entry.SourceId, StringComparison.Ordinal))?.Label
                    ?? entry.SourceId;

                matches.Add(new JsonObject
                {
                    ["snapshotId"] = snap.Id,
                    ["snapshotUtc"] = IsoUtc(snap.CreatedUtc),
                    ["pinned"] = snap.Pinned,
                    ["source"] = sourceLabel,
                    ["relativePath"] = entry.RelativePath,
                    ["sizeBytes"] = entry.Size,
                    ["lastModifiedUtc"] = IsoUtc(entry.LastWriteUtc),
                    ["status"] = changeStatus,
                });
            }
        }

        return new JsonObject
        {
            ["query"] = query,
            ["snapshotCount"] = snapshots.Count,
            ["truncated"] = truncated,
            ["matches"] = matches,
        };
    }

    private static bool SameChunks(BackupFileEntry a, BackupFileEntry b)
    {
        if (a.Size != b.Size || a.Chunks.Count != b.Chunks.Count) return false;
        for (int i = 0; i < a.Chunks.Count; i++)
        {
            if (!string.Equals(a.Chunks[i], b.Chunks[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string IsoUtc(DateTime utc) =>
        utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
