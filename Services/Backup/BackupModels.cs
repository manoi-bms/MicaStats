using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Kil0bitSystemMonitor.Services.Backup;

public sealed record BackupSourceSpec(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("rootPath")] string RootPath);

public sealed record BackupFileEntry(
    [property: JsonPropertyName("sourceId")] string SourceId,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("lastWriteUtcTicks")] long LastWriteUtcTicks,
    [property: JsonPropertyName("chunks")] IReadOnlyList<string> Chunks)
{
    [JsonIgnore]
    public DateTime LastWriteUtc => new(LastWriteUtcTicks, DateTimeKind.Utc);
}

public sealed record BackupSkippedFile(
    [property: JsonPropertyName("sourceId")] string SourceId,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record BackupSnapshot(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("createdUtc")] DateTime CreatedUtc,
    [property: JsonPropertyName("machineName")] string MachineName,
    [property: JsonPropertyName("pinned")] bool Pinned,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("totalFiles")] long TotalFiles,
    [property: JsonPropertyName("changedFiles")] long ChangedFiles,
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("changedBytes")] long ChangedBytes,
    [property: JsonPropertyName("vaultBytesWritten")] long VaultBytesWritten,
    [property: JsonPropertyName("sources")] IReadOnlyList<BackupSourceSpec> Sources,
    [property: JsonPropertyName("files")] IReadOnlyList<BackupFileEntry> Files,
    [property: JsonPropertyName("skipped")] IReadOnlyList<BackupSkippedFile> Skipped);

public sealed record BackupPackEntry(
    [property: JsonPropertyName("chunkId")] string ChunkId,
    [property: JsonPropertyName("packId")] string PackId,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("length")] int Length);

public enum BackupStage
{
    Idle = 0,
    Preparing = 1,
    Scanning = 2,
    BackingUp = 3,
    Committing = 4,
    Thinning = 5,
    Completed = 6,
    Paused = 7,
    Failed = 8,
    Cancelled = 9,
}

public enum BackupPauseReason
{
    None = 0,
    ManualPause = 1,
    FullscreenApp = 2,
    MeetingActive = 3,
    LowBattery = 4,
    DestinationOffline = 5,
}

/// <summary>
/// Coalesced immutable progress snapshot of an active or recently finished backup run.
/// </summary>
public sealed record BackupProgressSnapshot(
    BackupStage Stage,
    BackupPauseReason PauseReason,
    DateTime? StartedUtc,
    long FilesScanned,
    long KnownBaselineFiles,
    long FilesChanged,
    long FilesCompleted,
    long BytesChanged,
    long BytesProcessed,
    long VaultBytesWritten,
    long NewChunks,
    long ReusedChunks,
    int SkippedCount,
    double SourceReadBps,
    double VaultWriteBps,
    int? EtaSeconds,
    string CurrentFile,
    int PacksCommitted,
    int SnapshotsPruned,
    long BytesReclaimed,
    string? ErrorMessage = null)
{
    public static BackupProgressSnapshot Idle { get; } = new(
        BackupStage.Idle, BackupPauseReason.None, null,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, null, string.Empty, 0, 0, 0);

    public bool IsActive => Stage is BackupStage.Preparing or BackupStage.Scanning or BackupStage.BackingUp
        or BackupStage.Committing or BackupStage.Thinning or BackupStage.Paused;

    public long BytesSaved => Math.Max(0, BytesProcessed - VaultBytesWritten);

    public double DedupSavingsPercent =>
        BytesProcessed > 0 ? Math.Clamp(100.0 * BytesSaved / BytesProcessed, 0.0, 100.0) : 0.0;

    public double Percent => Stage switch
    {
        BackupStage.Preparing => 2.0,
        BackupStage.Scanning => KnownBaselineFiles > 0
            ? Math.Clamp(5.0 + 10.0 * FilesScanned / Math.Max(1L, KnownBaselineFiles), 5.0, 15.0)
            : 10.0,
        BackupStage.BackingUp or BackupStage.Paused => BytesChanged > 0
            ? Math.Clamp(15.0 + 75.0 * BytesProcessed / BytesChanged, 15.0, 90.0)
            : FilesChanged > 0
                ? Math.Clamp(15.0 + 75.0 * FilesCompleted / FilesChanged, 15.0, 90.0)
                : 90.0,
        BackupStage.Committing => 94.0,
        BackupStage.Thinning => 98.0,
        BackupStage.Completed => 100.0,
        _ => 0.0,
    };
}

public sealed record BackupRunRecord(
    [property: JsonPropertyName("startedUtc")] DateTime StartedUtc,
    [property: JsonPropertyName("finishedUtc")] DateTime FinishedUtc,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("snapshotId")] string? SnapshotId,
    [property: JsonPropertyName("filesScanned")] long FilesScanned,
    [property: JsonPropertyName("filesChanged")] long FilesChanged,
    [property: JsonPropertyName("bytesProcessed")] long BytesProcessed,
    [property: JsonPropertyName("vaultBytesWritten")] long VaultBytesWritten,
    [property: JsonPropertyName("snapshotsPruned")] int SnapshotsPruned,
    [property: JsonPropertyName("bytesReclaimed")] long BytesReclaimed,
    [property: JsonPropertyName("skipped")] IReadOnlyList<BackupSkippedFile> Skipped,
    [property: JsonPropertyName("error")] string? ErrorMessage = null);

/// <summary>Smart directory/file exclusions matching developer &amp; Windows transient caches by default, plus subtree <c>.micabackupignore</c> files.</summary>
public sealed class BackupExclusions
{
    public const string IgnoreFileName = ".micabackupignore";

    public static readonly IReadOnlyList<string> DefaultDirectoryNames =
    [
        "node_modules", "bin", "obj", ".vs", ".idea", "__pycache__", ".gradle", ".pytest_cache",
        "Temp", "INetCache", "CrashDumps", "$Recycle.Bin", "System Volume Information",
        "BackupKeys", "BackupCache",
    ];

    public static readonly IReadOnlyList<string> DefaultExtensions =
    [
        ".tmp", ".temp", ".bak", ".swp", ".lock", ".vhdx",
    ];

    private readonly HashSet<string> _dirNames;
    private readonly HashSet<string> _fileNames;
    private readonly HashSet<string> _extensions;
    private readonly List<string> _customSubstrings;

    public BackupExclusions(IEnumerable<string>? customPatterns = null, bool useDefaults = true)
    {
        _dirNames = new HashSet<string>(
            useDefaults ? DefaultDirectoryNames : Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        _fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _extensions = new HashSet<string>(
            useDefaults ? DefaultExtensions : Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        _customSubstrings = new List<string>();

        if (customPatterns != null)
            AddPatterns(customPatterns);
    }

    private BackupExclusions(
        HashSet<string> dirNames,
        HashSet<string> fileNames,
        HashSet<string> extensions,
        List<string> customSubstrings)
    {
        _dirNames = dirNames;
        _fileNames = fileNames;
        _extensions = extensions;
        _customSubstrings = customSubstrings;
    }

    /// <summary>
    /// Returns a child exclusion set incorporating any <c>.micabackupignore</c> rules found directly
    /// inside <paramref name="directoryPath"/>, or <c>this</c> when no ignore file exists.
    /// </summary>
    public BackupExclusions WithDirectoryIgnoreFile(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return this;

        string ignorePath = Path.Combine(directoryPath, IgnoreFileName);
        if (!File.Exists(ignorePath))
            return this;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(ignorePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return this;
        }

        var nextDirs = new HashSet<string>(_dirNames, StringComparer.OrdinalIgnoreCase);
        var nextFiles = new HashSet<string>(_fileNames, StringComparer.OrdinalIgnoreCase);
        var nextExts = new HashSet<string>(_extensions, StringComparer.OrdinalIgnoreCase);
        var nextSubs = new List<string>(_customSubstrings);

        var child = new BackupExclusions(nextDirs, nextFiles, nextExts, nextSubs);
        int beforeCount = nextDirs.Count + nextFiles.Count + nextExts.Count + nextSubs.Count;
        child.AddPatterns(lines);
        int afterCount = nextDirs.Count + nextFiles.Count + nextExts.Count + nextSubs.Count;
        return afterCount == beforeCount ? this : child;
    }

    private void AddPatterns(IEnumerable<string> patterns)
    {
        foreach (string raw in patterns)
        {
            string pattern = raw.Trim();
            if (pattern.Length == 0 || pattern.StartsWith('#'))
                continue;

            bool trailingSlash = pattern.EndsWith('/') || pattern.EndsWith('\\');
            string trimmedSlash = pattern.Trim('/');
            trimmedSlash = trimmedSlash.Trim('\\');
            if (trimmedSlash.Length == 0)
                continue;

            if (!trailingSlash && pattern.StartsWith("*.", StringComparison.Ordinal) && !pattern.AsSpan(2).ContainsAny('/', '\\', '*'))
            {
                _extensions.Add(pattern[1..]);
            }
            else if (!trimmedSlash.AsSpan().ContainsAny('/', '\\', '*'))
            {
                _dirNames.Add(trimmedSlash);
                if (!trailingSlash)
                    _fileNames.Add(trimmedSlash);
            }
            else
            {
                _customSubstrings.Add(trimmedSlash.Replace('/', '\\').Trim('*'));
            }
        }
    }

    public bool ShouldSkipDirectory(string fullPath, string vaultFullPath)
    {
        string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedVault = Path.GetFullPath(vaultFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalized, normalizedVault, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(normalizedVault + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return true;

        string name = Path.GetFileName(normalized);
        if (_dirNames.Contains(name)) return true;

        // Skip .git/objects/pack specifically if huge, or match custom path fragments.
        foreach (string fragment in _customSubstrings)
        {
            if (fragment.Length > 0 && normalized.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool ShouldSkipFile(string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        if (ext.Length > 0 && _extensions.Contains(ext)) return true;
        string name = Path.GetFileName(fullPath);
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true; // Office lock files
        if (_fileNames.Contains(name)) return true;

        foreach (string fragment in _customSubstrings)
        {
            if (fragment.Length > 0 && fullPath.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
