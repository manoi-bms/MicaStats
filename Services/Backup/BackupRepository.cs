using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Content-addressable, AES-256-GCM encrypted backup vault supporting 5-stage progress reporting,
/// crash-safe append-only packfiles, authenticated stat-cache delta scans, GFS thinning, and point-in-time restore.
/// </summary>
public sealed class BackupRepository : IDisposable
{
    public const int DefaultTargetPackBytes = 16 * 1024 * 1024;
    private const double CompactDeadRatioThreshold = 0.30;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions HeaderJsonOpts = new()
    {
        WriteIndented = true,
    };

    private readonly BackupVaultKeys _keys;
    private readonly FastCdcChunker _chunker;
    private readonly int _targetPackBytes;
    private readonly ConcurrentDictionary<string, BackupPackEntry> _index = new(StringComparer.Ordinal);
    private readonly object _snapshotLock = new();
    private List<BackupSnapshot>? _cachedSnapshots;
    private bool _disposed;

    public string VaultPath { get; }
    public BackupRepoHeader Header { get; private set; }

    private BackupRepository(
        string vaultPath,
        BackupRepoHeader header,
        BackupVaultKeys keys,
        FastCdcChunker? chunker = null,
        int targetPackBytes = DefaultTargetPackBytes)
    {
        VaultPath = Path.GetFullPath(vaultPath);
        Header = header;
        _keys = keys;
        _chunker = chunker ?? new FastCdcChunker();
        _targetPackBytes = Math.Max(64 * 1024, targetPackBytes);

        EnsureDirectories();
        CleanupInterruptedTempFiles();
        LoadAllIndexes();
    }

    public static bool HasVaultAt(string? vaultPath) =>
        !string.IsNullOrWhiteSpace(vaultPath) && File.Exists(Path.Combine(vaultPath, "repo.json"));

    public static BackupRepoHeader? ReadHeader(string vaultPath)
    {
        string file = Path.Combine(vaultPath, "repo.json");
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<BackupRepoHeader>(File.ReadAllText(file), HeaderJsonOpts);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static BackupRepository InitializeNew(
        string vaultPath,
        string passphrase,
        string? dpapiDirectory = null,
        int kdfIterations = BackupVaultKeys.DefaultKdfIterations,
        FastCdcChunker? chunker = null,
        int targetPackBytes = DefaultTargetPackBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultPath);
        string full = Path.GetFullPath(vaultPath);
        Directory.CreateDirectory(full);

        string repoFile = Path.Combine(full, "repo.json");
        if (File.Exists(repoFile))
            throw new InvalidOperationException("A backup vault already exists in this folder.");

        var (header, keys) = BackupVaultKeys.CreateNew(
            passphrase,
            dpapiDirectory ?? BackupVaultKeys.DefaultDpapiDirectory,
            kdfIterations);

        string json = JsonSerializer.Serialize(header, HeaderJsonOpts);
        WriteAtomicBytes(repoFile, Encoding.UTF8.GetBytes(json));
        return new BackupRepository(full, header, keys, chunker, targetPackBytes);
    }

    public static bool TryOpenWithLocalDpapi(
        string vaultPath,
        out BackupRepository? repository,
        string? dpapiDirectory = null,
        FastCdcChunker? chunker = null,
        int targetPackBytes = DefaultTargetPackBytes)
    {
        repository = null;
        var header = ReadHeader(vaultPath);
        if (header == null) return false;

        if (!BackupVaultKeys.TryUnlockWithLocalDpapi(
                header,
                dpapiDirectory ?? BackupVaultKeys.DefaultDpapiDirectory,
                out var keys) || keys == null)
        {
            return false;
        }

        repository = new BackupRepository(vaultPath, header, keys, chunker, targetPackBytes);
        return true;
    }

    public static bool TryOpenWithPassphrase(
        string vaultPath,
        string passphrase,
        out BackupRepository? repository,
        string? saveDpapiDirectory = null,
        FastCdcChunker? chunker = null,
        int targetPackBytes = DefaultTargetPackBytes)
    {
        repository = null;
        var header = ReadHeader(vaultPath);
        if (header == null) return false;

        if (!BackupVaultKeys.TryUnlockWithPassphrase(header, passphrase, out var keys, saveDpapiDirectory) || keys == null)
            return false;

        repository = new BackupRepository(vaultPath, header, keys, chunker, targetPackBytes);
        return true;
    }

    /// <summary>
    /// Rotates the vault's portable recovery passphrase in O(1) by re-wrapping the master and MAC keys in <c>repo.json</c>
    /// with a fresh 32-byte salt—without re-encrypting any packfiles or snapshots.
    /// When <paramref name="currentPassphrase"/> is provided, verifies it against the current header first.
    /// </summary>
    public bool RotatePassphrase(string newPassphrase, string? currentPassphrase = null, int? kdfIterations = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(newPassphrase) || newPassphrase.Length < 6)
            throw new ArgumentException("Use a recovery passphrase of at least 6 characters.", nameof(newPassphrase));

        lock (_snapshotLock)
        {
            if (currentPassphrase != null)
            {
                if (!BackupVaultKeys.TryUnlockWithPassphrase(Header, currentPassphrase, out var verified) || verified == null)
                    return false;
                verified.Dispose();
            }

            BackupRepoHeader updated = _keys.RewrapHeader(Header, newPassphrase, kdfIterations);
            string repoFile = Path.Combine(VaultPath, "repo.json");
            WriteAtomicBytes(repoFile, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(updated, HeaderJsonOpts)));
            Header = updated;
            return true;
        }
    }

    public IReadOnlyList<BackupSnapshot> ListSnapshots(bool forceReload = false)
    {
        lock (_snapshotLock)
        {
            if (_cachedSnapshots != null && !forceReload)
                return _cachedSnapshots;

            var list = new List<BackupSnapshot>();
            string snapDir = SnapshotsDirectory;
            if (Directory.Exists(snapDir))
            {
                foreach (string file in Directory.EnumerateFiles(snapDir, "*.snap"))
                {
                    try
                    {
                        byte[] raw = File.ReadAllBytes(file);
                        if (_keys.TryDecryptBlob(raw, out byte[] plain))
                        {
                            var snap = JsonSerializer.Deserialize<BackupSnapshot>(plain, JsonOpts);
                            if (snap != null) list.Add(snap);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                    {
                        // Ignore unreadable snapshot file without crashing listing.
                    }
                }
            }

            list.Sort((a, b) =>
            {
                int cmp = b.CreatedUtc.CompareTo(a.CreatedUtc);
                return cmp != 0 ? cmp : string.CompareOrdinal(b.Id, a.Id);
            });
            _cachedSnapshots = list;
            return list;
        }
    }

    public bool SetSnapshotPinned(string snapshotId, bool pinned)
    {
        lock (_snapshotLock)
        {
            var existing = ListSnapshots().FirstOrDefault(s => s.Id == snapshotId);
            if (existing == null) return false;
            if (existing.Pinned == pinned) return true;

            var updated = existing with { Pinned = pinned };
            string path = FindSnapshotFilePath(snapshotId) ?? SnapshotFilePath(updated.CreatedUtc, updated.Id);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOpts);
            WriteAtomicBytes(path, _keys.EncryptBlob(plain, allowCompress: true));
            _cachedSnapshots = null;
            return true;
        }
    }

    /// <summary>
    /// Executes a complete 5-stage Time Machine backup run (Prepare -> Scan -> Back up -> Commit -> Thin).
    /// </summary>
    public async Task<BackupRunRecord> RunBackupAsync(
        IReadOnlyList<BackupSourceSpec> sources,
        BackupExclusions? exclusions = null,
        Action? preBackupFlush = null,
        Func<BackupPauseReason>? checkPauseReason = null,
        Action<BackupProgressSnapshot>? onProgress = null,
        bool pinned = false,
        string label = "",
        BackupRetentionOptions? retention = null,
        DateTime? nowUtcOverride = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(sources);
        exclusions ??= new BackupExclusions();

        DateTime startedUtc = nowUtcOverride ?? DateTime.UtcNow;
        var baseline = ListSnapshots().FirstOrDefault();
        long knownBaselineFiles = baseline?.TotalFiles ?? 0;

        long filesScanned = 0;
        long filesChanged = 0;
        long filesCompleted = 0;
        long totalBytes = 0;
        long bytesChanged = 0;
        long bytesProcessed = 0;
        long vaultBytesWritten = 0;
        long newChunks = 0;
        long reusedChunks = 0;
        int packsCommitted = 0;
        int snapshotsPruned = 0;
        long bytesReclaimed = 0;
        string currentFile = string.Empty;
        var skipped = new List<BackupSkippedFile>();

        double ewmaReadBps = 0;
        double ewmaWriteBps = 0;
        var rateWatch = Stopwatch.StartNew();
        long lastRateTickMs = 0;
        long prevBytesProcessed = 0;
        long prevVaultWritten = 0;
        long lastEmitMs = -1_000;

        void Emit(BackupStage stage, BackupPauseReason pause = BackupPauseReason.None, bool force = false, string? error = null)
        {
            if (onProgress == null) return;
            long nowMs = rateWatch.ElapsedMilliseconds;
            if (!force && nowMs - lastEmitMs < 200) return;

            long dtMs = nowMs - lastRateTickMs;
            if (dtMs >= 200)
            {
                double dtSec = dtMs / 1000.0;
                double instRead = Math.Max(0, bytesProcessed - prevBytesProcessed) / dtSec;
                double instWrite = Math.Max(0, vaultBytesWritten - prevVaultWritten) / dtSec;
                ewmaReadBps = ewmaReadBps <= 0.1 ? instRead : 0.25 * instRead + 0.75 * ewmaReadBps;
                ewmaWriteBps = ewmaWriteBps <= 0.1 ? instWrite : 0.25 * instWrite + 0.75 * ewmaWriteBps;
                prevBytesProcessed = bytesProcessed;
                prevVaultWritten = vaultBytesWritten;
                lastRateTickMs = nowMs;
            }

            int? eta = null;
            if (stage == BackupStage.BackingUp && nowMs >= 1500 && ewmaReadBps > 1024 && bytesChanged > bytesProcessed)
            {
                double sec = (bytesChanged - bytesProcessed) / ewmaReadBps;
                eta = (int)Math.Clamp(Math.Ceiling(sec), 1, 86_400);
            }

            lastEmitMs = nowMs;
            onProgress(new BackupProgressSnapshot(
                Stage: stage,
                PauseReason: pause,
                StartedUtc: startedUtc,
                FilesScanned: filesScanned,
                KnownBaselineFiles: knownBaselineFiles,
                FilesChanged: filesChanged,
                FilesCompleted: filesCompleted,
                BytesChanged: bytesChanged,
                BytesProcessed: bytesProcessed,
                VaultBytesWritten: vaultBytesWritten,
                NewChunks: newChunks,
                ReusedChunks: reusedChunks,
                SkippedCount: skipped.Count,
                SourceReadBps: pause != BackupPauseReason.None ? 0 : ewmaReadBps,
                VaultWriteBps: pause != BackupPauseReason.None ? 0 : ewmaWriteBps,
                EtaSeconds: pause != BackupPauseReason.None ? null : eta,
                CurrentFile: currentFile,
                PacksCommitted: packsCommitted,
                SnapshotsPruned: snapshotsPruned,
                BytesReclaimed: bytesReclaimed,
                ErrorMessage: error));
        }

        async ValueTask WaitIfPausedAsync()
        {
            if (checkPauseReason == null) return;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                BackupPauseReason reason = checkPauseReason();
                if (reason == BackupPauseReason.None) return;
                Emit(BackupStage.Paused, reason, force: true);
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
        }

        try
        {
            // ---- Stage 1: Preparing ----
            Emit(BackupStage.Preparing, force: true);
            preBackupFlush?.Invoke();
            EnsureDirectories();
            await WaitIfPausedAsync().ConfigureAwait(false);

            // Build authenticated stat-cache lookup from the latest snapshot.
            var statCache = new Dictionary<(string SourceId, string RelPath), BackupFileEntry>(
                baseline?.Files.Count ?? 0);
            if (baseline != null)
            {
                foreach (var entry in baseline.Files)
                    statCache[(entry.SourceId, entry.RelativePath)] = entry;
            }

            // ---- Stage 2: Scanning changes ----
            Emit(BackupStage.Scanning, force: true);
            var unchangedEntries = new List<BackupFileEntry>();
            var pendingFiles = new List<(BackupSourceSpec Source, string FullPath, string RelPath, long Size, long LastWriteTicks)>();

            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(source.RootPath) || !Directory.Exists(source.RootPath))
                    continue;

                string rootFull = Path.GetFullPath(source.RootPath);
                var dirs = new Stack<(string Dir, BackupExclusions ActiveExclusions)>();
                dirs.Push((rootFull, exclusions));

                while (dirs.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    (string dir, BackupExclusions activeExclusions) = dirs.Pop();
                    BackupExclusions localExclusions = activeExclusions.WithDirectoryIgnoreFile(dir);

                    IEnumerable<string> subDirs;
                    try { subDirs = Directory.EnumerateDirectories(dir); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skipped.Add(new BackupSkippedFile(source.Id, SafeRelative(rootFull, dir), ex.Message));
                        continue;
                    }

                    foreach (string sub in subDirs)
                    {
                        try
                        {
                            var attr = File.GetAttributes(sub);
                            if ((attr & FileAttributes.ReparsePoint) != 0) continue; // Avoid symlink/junction loops.
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }

                        if (!localExclusions.ShouldSkipDirectory(sub, VaultPath))
                            dirs.Push((sub, localExclusions));
                    }

                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(dir); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skipped.Add(new BackupSkippedFile(source.Id, SafeRelative(rootFull, dir), ex.Message));
                        continue;
                    }

                    foreach (string file in files)
                    {
                        if (localExclusions.ShouldSkipFile(file)) continue;

                        FileInfo info;
                        try { info = new FileInfo(file); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            skipped.Add(new BackupSkippedFile(source.Id, SafeRelative(rootFull, file), ex.Message));
                            continue;
                        }

                        string rel = NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                        long len = info.Length;
                        long ticks = info.LastWriteTimeUtc.Ticks;

                        filesScanned++;
                        totalBytes += len;

                        if (statCache.TryGetValue((source.Id, rel), out var cached) &&
                            cached.Size == len &&
                            cached.LastWriteUtcTicks == ticks &&
                            AllChunksPresent(cached.Chunks))
                        {
                            unchangedEntries.Add(cached);
                        }
                        else
                        {
                            filesChanged++;
                            bytesChanged += len;
                            pendingFiles.Add((source, file, rel, len, ticks));
                        }

                        Emit(BackupStage.Scanning);
                    }
                }
            }

            // ---- Stage 3: Backing up changed files ----
            Emit(BackupStage.BackingUp, force: true);
            var backedUpChanged = new List<BackupFileEntry>(pendingFiles.Count);
            var retryQueue = new List<(BackupSourceSpec Source, string FullPath, string RelPath, long Size, long LastWriteTicks)>();
            await using var packWriter = new RollingPackWriter(this, _targetPackBytes, () => Interlocked.Increment(ref packsCommitted));

            async Task<bool> TryProcessFileAsync(
                (BackupSourceSpec Source, string FullPath, string RelPath, long Size, long LastWriteTicks) item,
                bool recordSkipOnError)
            {
                await WaitIfPausedAsync().ConfigureAwait(false);
                currentFile = item.Source.Label + "\\" + item.RelPath;
                Emit(BackupStage.BackingUp);

                long bytesFromThisFile = 0;
                try
                {
                    await using var stream = new FileStream(
                        item.FullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 64 * 1024,
                        options: FileOptions.SequentialScan);

                    long actualTicks = File.GetLastWriteTimeUtc(item.FullPath).Ticks;
                    long actualSize = stream.Length;
                    var chunks = new List<string>();

                    _chunker.Split(stream, chunk =>
                    {
                        ct.ThrowIfCancellationRequested();
                        string chunkId = _keys.ComputeChunkId(chunk);
                        chunks.Add(chunkId);

                        if (_index.ContainsKey(chunkId))
                        {
                            reusedChunks++;
                        }
                        else
                        {
                            byte[] encrypted = _keys.EncryptBlob(chunk, allowCompress: true);
                            packWriter.Append(chunkId, encrypted);
                            newChunks++;
                            vaultBytesWritten += encrypted.Length;
                        }

                        bytesFromThisFile += chunk.Length;
                        bytesProcessed += chunk.Length;
                        Emit(BackupStage.BackingUp);
                    });

                    backedUpChanged.Add(new BackupFileEntry(item.Source.Id, item.RelPath, actualSize, actualTicks, chunks));
                    filesCompleted++;
                    Emit(BackupStage.BackingUp);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Roll back partial processed byte counter if the file locked mid-stream so Retry stays accurate.
                    bytesProcessed = Math.Max(0, bytesProcessed - bytesFromThisFile);
                    if (recordSkipOnError)
                    {
                        skipped.Add(new BackupSkippedFile(item.Source.Id, item.RelPath, ex.Message));
                    }
                    return false;
                }
            }

            foreach (var item in pendingFiles)
            {
                if (!await TryProcessFileAsync(item, recordSkipOnError: false).ConfigureAwait(false))
                    retryQueue.Add(item);
            }

            if (retryQueue.Count > 0)
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                foreach (var retryItem in retryQueue)
                {
                    await TryProcessFileAsync(retryItem, recordSkipOnError: true).ConfigureAwait(false);
                }
            }

            // ---- Stage 4: Committing packfiles, index, and snapshot manifest ----
            currentFile = string.Empty;
            Emit(BackupStage.Committing, force: true);
            packWriter.SealAndCommit();

            var allEntries = new List<BackupFileEntry>(unchangedEntries.Count + backedUpChanged.Count);
            allEntries.AddRange(unchangedEntries);
            allEntries.AddRange(backedUpChanged);
            allEntries.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.SourceId, b.SourceId);
                return c != 0 ? c : string.CompareOrdinal(a.RelativePath, b.RelativePath);
            });

            DateTime snapTime = nowUtcOverride ?? DateTime.UtcNow;
            string snapId = CreateSnapshotId(snapTime);
            var snapshot = new BackupSnapshot(
                Id: snapId,
                CreatedUtc: snapTime,
                MachineName: Environment.MachineName,
                Pinned: pinned,
                Label: label,
                TotalFiles: allEntries.Count,
                ChangedFiles: backedUpChanged.Count,
                TotalBytes: allEntries.Sum(f => f.Size),
                ChangedBytes: backedUpChanged.Sum(f => f.Size),
                VaultBytesWritten: vaultBytesWritten,
                Sources: sources.ToList(),
                Files: allEntries,
                Skipped: skipped);

            byte[] snapPlain = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOpts);
            byte[] snapEncrypted = _keys.EncryptBlob(snapPlain, allowCompress: true);
            WriteAtomicBytes(SnapshotFilePath(snapTime, snapId), snapEncrypted);
            lock (_snapshotLock) { _cachedSnapshots = null; }

            // ---- Stage 5: Thinning old snapshots & compacting unreferenced packs ----
            Emit(BackupStage.Thinning, force: true);
            var (pruned, reclaimed) = ApplyRetentionAndCompact(snapTime, retention ?? BackupRetentionOptions.Default);
            snapshotsPruned = pruned;
            bytesReclaimed = reclaimed;

            Emit(BackupStage.Completed, force: true);
            string status = skipped.Count == 0 ? "Succeeded" : "CompletedWithWarnings";
            return new BackupRunRecord(
                StartedUtc: startedUtc,
                FinishedUtc: DateTime.UtcNow,
                Status: status,
                SnapshotId: snapId,
                FilesScanned: filesScanned,
                FilesChanged: backedUpChanged.Count,
                BytesProcessed: bytesProcessed,
                VaultBytesWritten: vaultBytesWritten,
                SnapshotsPruned: snapshotsPruned,
                BytesReclaimed: bytesReclaimed,
                Skipped: skipped);
        }
        catch (OperationCanceledException)
        {
            CleanupInterruptedTempFiles();
            Emit(BackupStage.Cancelled, force: true);
            return new BackupRunRecord(
                StartedUtc: startedUtc,
                FinishedUtc: DateTime.UtcNow,
                Status: "Cancelled",
                SnapshotId: null,
                FilesScanned: filesScanned,
                FilesChanged: filesCompleted,
                BytesProcessed: bytesProcessed,
                VaultBytesWritten: vaultBytesWritten,
                SnapshotsPruned: 0,
                BytesReclaimed: 0,
                Skipped: skipped);
        }
        catch (Exception ex)
        {
            CleanupInterruptedTempFiles();
            Emit(BackupStage.Failed, force: true, error: ex.Message);
            return new BackupRunRecord(
                StartedUtc: startedUtc,
                FinishedUtc: DateTime.UtcNow,
                Status: "Failed",
                SnapshotId: null,
                FilesScanned: filesScanned,
                FilesChanged: filesCompleted,
                BytesProcessed: bytesProcessed,
                VaultBytesWritten: vaultBytesWritten,
                SnapshotsPruned: 0,
                BytesReclaimed: 0,
                Skipped: skipped,
                ErrorMessage: ex.Message);
        }
    }

    /// <summary>Reconstructs and authenticates every chunk of <paramref name="entry"/> into memory.</summary>
    public byte[] ReadFileBytes(BackupFileEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Chunks.Count == 0) return Array.Empty<byte>();

        using var ms = new MemoryStream((int)Math.Min(entry.Size, 64 * 1024 * 1024));
        CopyEntryToStream(entry, ms);
        return ms.ToArray();
    }

    public void CopyEntryToStream(BackupFileEntry entry, Stream destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(destination);

        foreach (string chunkId in entry.Chunks)
        {
            byte[] plain = ReadVerifiedChunk(chunkId);
            destination.Write(plain, 0, plain.Length);
        }
    }

    /// <summary>Reads up to <paramref name="maxBytes"/> for inline DiffPlex text comparison.</summary>
    public bool TryReadTextPreview(BackupFileEntry entry, int maxBytes, out string text, out bool isBinaryOrTooLarge)
    {
        text = string.Empty;
        isBinaryOrTooLarge = false;
        if (entry.Size > maxBytes)
        {
            isBinaryOrTooLarge = true;
            return false;
        }

        byte[] raw = ReadFileBytes(entry);
        int inspect = Math.Min(raw.Length, 4096);
        for (int i = 0; i < inspect; i++)
        {
            if (raw[i] == 0)
            {
                isBinaryOrTooLarge = true;
                return false;
            }
        }

        text = Encoding.UTF8.GetString(raw);
        return true;
    }

    /// <summary>Safe default restore: writes <c>name (Restored yyyy-MM-dd HH-mm).ext</c> beside the original file without overwriting.</summary>
    public string RestoreFileCopy(BackupSnapshot snapshot, BackupFileEntry entry, string? targetOriginalPath = null)
    {
        string basePath = targetOriginalPath ?? ResolveDefaultTargetPath(snapshot, entry);
        string directory = Path.GetDirectoryName(basePath)
            ?? throw new InvalidOperationException("Target path has no parent directory.");
        Directory.CreateDirectory(directory);

        string stem = Path.GetFileNameWithoutExtension(basePath);
        string ext = Path.GetExtension(basePath);
        string stamp = snapshot.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH-mm", System.Globalization.CultureInfo.InvariantCulture);

        string candidate = Path.Combine(directory, $"{stem} (Restored {stamp}){ext}");
        int suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem} (Restored {stamp} #{suffix}){ext}");
            suffix++;
        }

        WriteEntryAtomically(entry, candidate, entry.LastWriteUtc);
        return candidate;
    }

    /// <summary>Atomically replaces the target file on disk with the snapshot version.</summary>
    public string RestoreFileReplace(BackupSnapshot snapshot, BackupFileEntry entry, string? targetPath = null)
    {
        string destination = targetPath ?? ResolveDefaultTargetPath(snapshot, entry);
        string directory = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("Target path has no parent directory.");
        Directory.CreateDirectory(directory);

        WriteEntryAtomically(entry, destination, entry.LastWriteUtc);
        return destination;
    }

    /// <summary>Restores a snapshot (or filtered source/subfolder) into <paramref name="destinationRoot"/>.</summary>
    public int RestoreSnapshotToDirectory(
        BackupSnapshot snapshot,
        string destinationRoot,
        string? sourceIdFilter = null,
        string? relativePrefixFilter = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRoot);
        string fullRoot = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(fullRoot);

        string? normPrefix = string.IsNullOrWhiteSpace(relativePrefixFilter)
            ? null
            : NormalizeRelativePath(relativePrefixFilter).TrimEnd('/') + "/";

        bool multiSource = sourceIdFilter == null && snapshot.Sources.Count > 1;
        int restored = 0;

        foreach (var entry in snapshot.Files)
        {
            if (sourceIdFilter != null && !string.Equals(entry.SourceId, sourceIdFilter, StringComparison.Ordinal))
                continue;
            if (normPrefix != null &&
                !string.Equals(entry.RelativePath, normPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                !entry.RelativePath.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string subPath = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            string target = multiSource
                ? Path.GetFullPath(Path.Combine(fullRoot, entry.SourceId, subPath))
                : Path.GetFullPath(Path.Combine(fullRoot, subPath));

            if (!target.StartsWith(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to restore path outside destination root.");

            WriteEntryAtomically(entry, target, entry.LastWriteUtc);
            restored++;
        }

        return restored;
    }

    /// <summary>Anti-bit-rot scrubber: verifies AES-GCM tags and HMAC chunk hashes across up to <paramref name="maxChunks"/> chunks.</summary>
    public (int VerifiedChunks, int CorruptedChunks) VerifyIntegritySample(int maxChunks = 250)
    {
        int verified = 0;
        int corrupted = 0;
        foreach (var kvp in _index.Take(Math.Max(1, maxChunks)))
        {
            try
            {
                _ = ReadVerifiedChunk(kvp.Key);
                verified++;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or InvalidDataException)
            {
                corrupted++;
            }
        }
        return (verified, corrupted);
    }

    /// <summary>
    /// Rolling anti-bit-rot scrubber: deterministically orders packfiles and verifies AES-256-GCM tags
    /// on every chunk in the next <paramref name="maxPacks"/> packfiles starting at <paramref name="packCursor"/>.
    /// </summary>
    public (int VerifiedChunks, int CorruptedChunks, int NextPackCursor) VerifyRollingPacks(int maxPacks = 2, int packCursor = 0)
    {
        var byPack = _index.Values
            .GroupBy(e => e.PackId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        if (byPack.Count == 0)
            return (0, 0, 0);

        int countToCheck = Math.Clamp(maxPacks, 1, byPack.Count);
        int start = ((packCursor % byPack.Count) + byPack.Count) % byPack.Count;
        int verified = 0;
        int corrupted = 0;

        for (int i = 0; i < countToCheck; i++)
        {
            var packGroup = byPack[(start + i) % byPack.Count];
            foreach (var entry in packGroup.OrderBy(e => e.Offset))
            {
                try
                {
                    _ = ReadVerifiedChunk(entry.ChunkId);
                    verified++;
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or InvalidDataException)
                {
                    corrupted++;
                }
            }
        }

        int nextCursor = (start + countToCheck) % byPack.Count;
        return (verified, corrupted, nextCursor);
    }

    public (int PrunedSnapshots, long ReclaimedBytes) ApplyRetentionAndCompact(
        DateTime nowUtc,
        BackupRetentionOptions? options = null)
    {
        List<BackupSnapshot> all;
        lock (_snapshotLock)
        {
            all = ListSnapshots(forceReload: true).ToList();
        }

        var summaries = all.Select(s => new BackupSnapshotSummary(s.Id, s.CreatedUtc, s.Pinned)).ToList();
        var (keepIds, expireIds) = BackupRetentionPolicy.Evaluate(summaries, nowUtc, options);
        if (expireIds.Count == 0 && all.Count > 0)
        {
            long reclaimedOnly = CompactDeadPacks(all);
            return (0, reclaimedOnly);
        }

        var keepSet = new HashSet<string>(keepIds, StringComparer.Ordinal);
        int deletedSnaps = 0;
        foreach (string id in expireIds)
        {
            string? path = FindSnapshotFilePath(id);
            if (path != null && File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                    deletedSnaps++;
                }
                catch (IOException) { }
            }
        }

        List<BackupSnapshot> surviving;
        lock (_snapshotLock)
        {
            _cachedSnapshots = null;
            surviving = ListSnapshots(forceReload: true).Where(s => keepSet.Contains(s.Id)).ToList();
        }

        long reclaimed = CompactDeadPacks(surviving);
        return (deletedSnaps, reclaimed);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _keys.Dispose();
    }

    private long CompactDeadPacks(IReadOnlyList<BackupSnapshot> surviving)
    {
        var liveChunks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snap in surviving)
        {
            foreach (var file in snap.Files)
            {
                foreach (string chunk in file.Chunks)
                    liveChunks.Add(chunk);
            }
        }

        var entriesByPack = _index.Values
            .GroupBy(e => e.PackId, StringComparer.Ordinal)
            .ToList();

        long reclaimedBytes = 0;
        bool indexChanged = false;
        using var repacker = new RollingPackWriter(this, _targetPackBytes, onPackSealed: null);

        foreach (var group in entriesByPack)
        {
            string packId = group.Key;
            string packPath = PackFilePath(packId);
            if (!File.Exists(packPath)) continue;

            long totalBytesInPack = group.Sum(e => (long)e.Length);
            long liveBytesInPack = group.Where(e => liveChunks.Contains(e.ChunkId)).Sum(e => (long)e.Length);
            long deadBytes = totalBytesInPack - liveBytesInPack;
            if (totalBytesInPack <= 0) continue;

            double deadRatio = (double)deadBytes / totalBytesInPack;
            if (liveBytesInPack > 0 && deadRatio < CompactDeadRatioThreshold)
                continue;

            // Copy surviving encrypted chunks verbatim into a new compacted packfile before deleting the old pack.
            var liveInThisPack = group.Where(e => liveChunks.Contains(e.ChunkId)).OrderBy(e => e.Offset).ToList();
            if (liveInThisPack.Count > 0)
            {
                using var sourcePack = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                foreach (var liveEntry in liveInThisPack)
                {
                    byte[] encrypted = new byte[liveEntry.Length];
                    sourcePack.Seek(liveEntry.Offset, SeekOrigin.Begin);
                    sourcePack.ReadExactly(encrypted);
                    repacker.Append(liveEntry.ChunkId, encrypted);
                }
            }

            repacker.SealAndCommit();

            foreach (var deadEntry in group.Where(e => !liveChunks.Contains(e.ChunkId)))
            {
                _index.TryRemove(deadEntry.ChunkId, out _);
            }

            long oldFileLen = new FileInfo(packPath).Length;
            try
            {
                File.Delete(packPath);
                string oldIdx = IndexFilePath(packId);
                if (File.Exists(oldIdx)) File.Delete(oldIdx);
                reclaimedBytes += deadBytes > 0 ? deadBytes : oldFileLen;
                indexChanged = true;
            }
            catch (IOException) { }
        }

        if (indexChanged)
        {
            RebuildConsolidatedIndexIfNeeded();
        }

        return reclaimedBytes;
    }

    private void RebuildConsolidatedIndexIfNeeded()
    {
        // Each sealed pack already wrote its own .idx; remove any orphan .idx whose pack was compacted away.
        string idxDir = IndexDirectory;
        if (!Directory.Exists(idxDir)) return;
        foreach (string idxFile in Directory.EnumerateFiles(idxDir, "*.idx"))
        {
            string packId = Path.GetFileNameWithoutExtension(idxFile);
            if (!File.Exists(PackFilePath(packId)))
            {
                try { File.Delete(idxFile); } catch (IOException) { }
            }
        }
    }

    private byte[] ReadVerifiedChunk(string chunkId)
    {
        if (!_index.TryGetValue(chunkId, out var loc))
            throw new InvalidDataException($"Missing chunk '{chunkId}' in backup vault index.");

        string packPath = PackFilePath(loc.PackId);
        if (!File.Exists(packPath))
            throw new FileNotFoundException($"Missing packfile '{loc.PackId}' in backup vault.", packPath);

        byte[] packet = new byte[loc.Length];
        using (var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (loc.Offset < 0 || loc.Offset + loc.Length > fs.Length)
                throw new InvalidDataException($"Corrupted pack bounds for chunk '{chunkId}'.");
            fs.Seek(loc.Offset, SeekOrigin.Begin);
            fs.ReadExactly(packet);
        }

        if (!_keys.TryDecryptBlob(packet, out byte[] plain))
            throw new CryptographicException($"Chunk '{chunkId}' failed AES-256-GCM authentication.");

        string actualId = _keys.ComputeChunkId(plain);
        if (!string.Equals(actualId, chunkId, StringComparison.Ordinal))
            throw new CryptographicException($"Chunk '{chunkId}' content hash mismatch.");

        return plain;
    }

    private void WriteEntryAtomically(BackupFileEntry entry, string destinationPath, DateTime lastWriteUtc)
    {
        string dir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, "." + Path.GetFileName(destinationPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".restore.tmp");

        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                CopyEntryToStream(entry, fs);
                fs.Flush(flushToDisk: true);
            }

            File.SetLastWriteTimeUtc(temp, lastWriteUtc);
            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    private static string ResolveDefaultTargetPath(BackupSnapshot snapshot, BackupFileEntry entry)
    {
        var source = snapshot.Sources.FirstOrDefault(s => string.Equals(s.Id, entry.SourceId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Source '{entry.SourceId}' is not defined in snapshot '{snapshot.Id}'.");

        string rootFull = Path.GetFullPath(source.RootPath);
        string combined = Path.GetFullPath(Path.Combine(rootFull, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to restore path outside source root.");
        return combined;
    }

    private bool AllChunksPresent(IReadOnlyList<string> chunks)
    {
        for (int i = 0; i < chunks.Count; i++)
        {
            if (!_index.ContainsKey(chunks[i])) return false;
        }
        return true;
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(VaultPath);
        Directory.CreateDirectory(PacksDirectory);
        Directory.CreateDirectory(IndexDirectory);
        Directory.CreateDirectory(SnapshotsDirectory);
    }

    private void CleanupInterruptedTempFiles()
    {
        if (!Directory.Exists(VaultPath)) return;
        foreach (string tmp in Directory.EnumerateFiles(VaultPath, "*.tmp", SearchOption.AllDirectories))
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    private void LoadAllIndexes()
    {
        _index.Clear();
        if (!Directory.Exists(IndexDirectory)) return;

        foreach (string file in Directory.EnumerateFiles(IndexDirectory, "*.idx"))
        {
            try
            {
                byte[] encrypted = File.ReadAllBytes(file);
                if (!_keys.TryDecryptBlob(encrypted, out byte[] plain)) continue;
                var entries = JsonSerializer.Deserialize<List<BackupPackEntry>>(plain, JsonOpts);
                if (entries == null) continue;

                foreach (var entry in entries)
                {
                    if (File.Exists(PackFilePath(entry.PackId)))
                        _index[entry.ChunkId] = entry;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }
    }

    private string PacksDirectory => Path.Combine(VaultPath, "packs");
    private string IndexDirectory => Path.Combine(VaultPath, "index");
    private string SnapshotsDirectory => Path.Combine(VaultPath, "snapshots");

    private string PackFilePath(string packId)
    {
        string shard = packId.Length >= 2 ? packId[..2] : "00";
        return Path.Combine(PacksDirectory, shard, packId + ".pack");
    }

    private string IndexFilePath(string packId) => Path.Combine(IndexDirectory, packId + ".idx");

    private string SnapshotFilePath(DateTime createdUtc, string id) =>
        Path.Combine(SnapshotsDirectory, $"{createdUtc:yyyyMMdd-HHmmssfff}-{id}.snap");

    private string? FindSnapshotFilePath(string snapshotId)
    {
        if (!Directory.Exists(SnapshotsDirectory)) return null;
        return Directory.EnumerateFiles(SnapshotsDirectory, $"*-{snapshotId}.snap").FirstOrDefault();
    }

    private static string CreateSnapshotId(DateTime utc)
    {
        Span<byte> rand = stackalloc byte[4];
        RandomNumberGenerator.Fill(rand);
        return $"{utc:yyyyMMddHHmmss}-{Convert.ToHexString(rand).ToLowerInvariant()}";
    }

    private static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace('\\', '/').TrimStart('/');

    private static string SafeRelative(string root, string target)
    {
        try { return NormalizeRelativePath(Path.GetRelativePath(root, target)); }
        catch { return target; }
    }

    private static void WriteAtomicBytes(string destinationPath, ReadOnlySpan<byte> data)
    {
        string dir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(dir);
        string temp = destinationPath + ".tmp";
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        File.Move(temp, destinationPath, overwrite: true);
    }

    private sealed class RollingPackWriter : IDisposable, IAsyncDisposable
    {
        private readonly BackupRepository _repo;
        private readonly int _targetBytes;
        private readonly Action? _onPackSealed;
        private string? _packId;
        private string? _tempPackPath;
        private FileStream? _stream;
        private readonly List<BackupPackEntry> _pendingEntries = new();

        public RollingPackWriter(BackupRepository repo, int targetBytes, Action? onPackSealed)
        {
            _repo = repo;
            _targetBytes = targetBytes;
            _onPackSealed = onPackSealed;
        }

        public void Append(string chunkId, ReadOnlySpan<byte> encryptedBlob)
        {
            if (_repo._index.ContainsKey(chunkId) || _pendingEntries.Any(e => e.ChunkId == chunkId))
                return;

            EnsureOpenStream();
            long offset = _stream!.Position;
            _stream.Write(encryptedBlob);
            _pendingEntries.Add(new BackupPackEntry(chunkId, _packId!, offset, encryptedBlob.Length));

            if (_stream.Position >= _targetBytes)
                SealAndCommit();
        }

        public void SealAndCommit()
        {
            if (_stream == null || _packId == null || _tempPackPath == null) return;

            string packId = _packId;
            string tempPath = _tempPackPath;
            var entries = _pendingEntries.ToList();

            _stream.Flush(flushToDisk: true);
            _stream.Dispose();
            _stream = null;
            _packId = null;
            _tempPackPath = null;
            _pendingEntries.Clear();

            if (entries.Count == 0)
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
                return;
            }

            string finalPackPath = _repo.PackFilePath(packId);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPackPath)!);
            File.Move(tempPath, finalPackPath, overwrite: true);

            byte[] idxPlain = JsonSerializer.SerializeToUtf8Bytes(entries, JsonOpts);
            byte[] idxEncrypted = _repo._keys.EncryptBlob(idxPlain, allowCompress: true);
            WriteAtomicBytes(_repo.IndexFilePath(packId), idxEncrypted);

            foreach (var entry in entries)
                _repo._index[entry.ChunkId] = entry;

            _onPackSealed?.Invoke();
        }

        private void EnsureOpenStream()
        {
            if (_stream != null) return;
            Span<byte> idBytes = stackalloc byte[16];
            RandomNumberGenerator.Fill(idBytes);
            _packId = Convert.ToHexString(idBytes).ToLowerInvariant();

            string finalPath = _repo.PackFilePath(_packId);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            _tempPackPath = finalPath + ".tmp";
            _stream = new FileStream(_tempPackPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
        }

        public void Dispose()
        {
            if (_stream != null)
            {
                string? tmp = _tempPackPath;
                _stream.Dispose();
                _stream = null;
                if (tmp != null && File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch (IOException) { }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
