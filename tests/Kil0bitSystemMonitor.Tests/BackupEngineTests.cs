using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Services.Backup;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BackupEngineTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _vaultDir;
    private readonly string _dpapiDir;
    private readonly string _restoreDir;

    public BackupEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaStatsBackupTests-" + Guid.NewGuid().ToString("N"));
        _sourceDir = Path.Combine(_tempRoot, "source");
        _vaultDir = Path.Combine(_tempRoot, "vault");
        _dpapiDir = Path.Combine(_tempRoot, "dpapi");
        _restoreDir = Path.Combine(_tempRoot, "restore");
        Directory.CreateDirectory(_sourceDir);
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
    public void fastcdc_preserves_later_chunks_after_prefix_insertion()
    {
        var chunker = new FastCdcChunker(minSize: 1024, avgSize: 4096, maxSize: 16384);
        var rng = new Random(42);
        byte[] original = new byte[128 * 1024];
        rng.NextBytes(original);

        byte[] inserted = new byte[333];
        rng.NextBytes(inserted);
        byte[] modified = new byte[inserted.Length + original.Length];
        inserted.CopyTo(modified, 0);
        original.CopyTo(modified, inserted.Length);

        var origSlices = chunker.SplitOffsets(original)
            .Select(s => Convert.ToHexString(SHA256.HashData(original.AsSpan(s.Offset, s.Length))))
            .ToHashSet();
        var modSlices = chunker.SplitOffsets(modified)
            .Select(s => Convert.ToHexString(SHA256.HashData(modified.AsSpan(s.Offset, s.Length))))
            .ToList();

        int reused = modSlices.Count(origSlices.Contains);
        Assert.True(reused >= modSlices.Count / 2, $"Expected FastCDC boundary resynchronization, reused {reused}/{modSlices.Count} chunks.");
    }

    [Fact]
    public void dual_slot_vault_unlocks_with_local_dpapi_and_recovers_on_new_pc_with_passphrase_only()
    {
        using (var created = BackupRepository.InitializeNew(_vaultDir, "correct-horse-battery-staple", _dpapiDir, kdfIterations: 12_000))
        {
            Assert.True(BackupRepository.HasVaultAt(_vaultDir));
        }

        // Silent hourly unlock via DPAPI slot on this PC:
        Assert.True(BackupRepository.TryOpenWithLocalDpapi(_vaultDir, out var fromDpapi, _dpapiDir));
        fromDpapi!.Dispose();

        // Simulate total PC loss (delete local DPAPI key directory completely):
        Directory.Delete(_dpapiDir, recursive: true);
        Assert.False(BackupRepository.TryOpenWithLocalDpapi(_vaultDir, out _, _dpapiDir));

        // Wrong passphrase rejected:
        Assert.False(BackupRepository.TryOpenWithPassphrase(_vaultDir, "wrong-passphrase", out _));

        // Correct recovery passphrase unlocks and re-seeds DPAPI slot:
        Assert.True(BackupRepository.TryOpenWithPassphrase(_vaultDir, "correct-horse-battery-staple", out var recovered, saveDpapiDirectory: _dpapiDir));
        recovered!.Dispose();
        Assert.True(BackupRepository.TryOpenWithLocalDpapi(_vaultDir, out var reseeded, _dpapiDir));
        reseeded!.Dispose();
    }

    [Fact]
    public async Task five_stage_backup_deduplicates_edits_tracks_progress_and_restores_safely()
    {
        var chunker = new FastCdcChunker(minSize: 1024, avgSize: 4096, maxSize: 16384);
        using var repo = BackupRepository.InitializeNew(
            _vaultDir, "pass-1234", _dpapiDir, kdfIterations: 10_000, chunker: chunker, targetPackBytes: 64 * 1024);

        var rng = new Random(99);
        byte[] largePayload = new byte[96 * 1024];
        rng.NextBytes(largePayload);

        string notesFile = Path.Combine(_sourceDir, "notes", "roadmap.md");
        string bigFile = Path.Combine(_sourceDir, "assets", "dataset.bin");
        string ignoredNodeMod = Path.Combine(_sourceDir, "node_modules", "pkg", "index.js");
        Directory.CreateDirectory(Path.GetDirectoryName(notesFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bigFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(ignoredNodeMod)!);

        await File.WriteAllTextAsync(notesFile, "# V1\nInitial content line 1\n");
        await File.WriteAllBytesAsync(bigFile, largePayload);
        await File.WriteAllTextAsync(ignoredNodeMod, "module.exports = {};");

        var sources = new[] { new BackupSourceSpec("work", "Workspace", _sourceDir) };
        var seenStages = new List<BackupStage>();

        var run1 = await repo.RunBackupAsync(
            sources,
            onProgress: p => { if (seenStages.LastOrDefault() != p.Stage) seenStages.Add(p.Stage); },
            nowUtcOverride: new DateTime(2026, 11, 19, 1, 0, 0, DateTimeKind.Utc));

        Assert.Equal("Succeeded", run1.Status);
        Assert.Contains(BackupStage.Preparing, seenStages);
        Assert.Contains(BackupStage.Scanning, seenStages);
        Assert.Contains(BackupStage.BackingUp, seenStages);
        Assert.Contains(BackupStage.Committing, seenStages);
        Assert.Contains(BackupStage.Thinning, seenStages);
        Assert.Contains(BackupStage.Completed, seenStages);
        Assert.Equal(2, run1.FilesScanned); // node_modules excluded automatically

        // Run 2: modify only 16 bytes at the end of the 96 KB file + edit note.
        byte[] editedPayload = (byte[])largePayload.Clone();
        Encoding.ASCII.GetBytes("TAIL-EDIT-123456").CopyTo(editedPayload, editedPayload.Length - 16);
        await File.WriteAllBytesAsync(bigFile, editedPayload);
        File.SetLastWriteTimeUtc(bigFile, DateTime.UtcNow.AddMinutes(2));
        await File.WriteAllTextAsync(notesFile, "# V2\nUpdated content line 1\n");
        File.SetLastWriteTimeUtc(notesFile, DateTime.UtcNow.AddMinutes(2));

        BackupProgressSnapshot? finalProgress = null;
        var run2 = await repo.RunBackupAsync(
            sources,
            onProgress: p => finalProgress = p,
            nowUtcOverride: new DateTime(2026, 11, 19, 2, 0, 0, DateTimeKind.Utc));

        Assert.Equal("Succeeded", run2.Status);
        Assert.NotNull(finalProgress);
        Assert.True(finalProgress!.ReusedChunks > 0, "Expected unchanged FastCDC chunks inside dataset.bin to be deduplicated.");
        Assert.True(run2.VaultBytesWritten < run1.VaultBytesWritten / 2,
            $"Expected incremental run ({run2.VaultBytesWritten} B) to write far less than initial run ({run1.VaultBytesWritten} B).");

        var snapshots = repo.ListSnapshots();
        Assert.Equal(2, snapshots.Count);
        var olderSnap = snapshots.Last();
        var olderNote = olderSnap.Files.Single(f => f.RelativePath == "notes/roadmap.md");

        // Safe RestoreCopy keeps V2 intact and writes a timestamped copy beside it:
        string copyPath = repo.RestoreFileCopy(olderSnap, olderNote);
        Assert.True(File.Exists(copyPath));
        Assert.Equal("# V1\nInitial content line 1\n", await File.ReadAllTextAsync(copyPath));
        Assert.Equal("# V2\nUpdated content line 1\n", await File.ReadAllTextAsync(notesFile));

        // Full snapshot restore to clean directory:
        int count = repo.RestoreSnapshotToDirectory(snapshots.First(), _restoreDir);
        Assert.Equal(2, count);
        Assert.Equal(editedPayload, await File.ReadAllBytesAsync(Path.Combine(_restoreDir, "assets", "dataset.bin")));

        var (verified, corrupted) = repo.VerifyIntegritySample();
        Assert.True(verified > 0);
        Assert.Equal(0, corrupted);
    }

    [Fact]
    public async Task tampered_packfile_is_detected_by_aes_gcm_authentication()
    {
        using var repo = BackupRepository.InitializeNew(_vaultDir, "secret", _dpapiDir, kdfIterations: 10_000);
        string file = Path.Combine(_sourceDir, "secret.txt");
        await File.WriteAllTextAsync(file, "Confidential payload protected by AES-256-GCM.");

        await repo.RunBackupAsync([new BackupSourceSpec("src", "Source", _sourceDir)]);
        var snap = Assert.Single(repo.ListSnapshots());
        var entry = Assert.Single(snap.Files);

        string packFile = Directory.EnumerateFiles(Path.Combine(_vaultDir, "packs"), "*.pack", SearchOption.AllDirectories).Single();
        byte[] bytes = await File.ReadAllBytesAsync(packFile);
        bytes[^10] ^= 0xFF; // Flip bits inside ciphertext/tag
        await File.WriteAllBytesAsync(packFile, bytes);

        Assert.Throws<CryptographicException>(() => repo.ReadFileBytes(entry));
        var (_, corrupted) = repo.VerifyIntegritySample();
        Assert.Equal(1, corrupted);
    }

    [Fact]
    public void gfs_retention_policy_keeps_pinned_hourly_daily_and_weekly_buckets()
    {
        DateTime now = new(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var snaps = new List<BackupSnapshotSummary>
        {
            // Two snapshots in the same recent hour -> keeps newest of that hour
            new("h1-new", now.AddMinutes(-10), Pinned: false),
            new("h1-old", now.AddMinutes(-45), Pinned: false),
            // One from 5 hours ago -> kept (hourly)
            new("h5", now.AddHours(-5), Pinned: false),
            // Two on the same day 5 days ago -> keeps newest of that day, expires older unless pinned
            new("d5-new", now.AddDays(-5).AddHours(-1), Pinned: false),
            new("d5-old", now.AddDays(-5).AddHours(-6), Pinned: false),
            new("d5-pinned", now.AddDays(-5).AddHours(-9), Pinned: true),
            // Two in the same ISO week 45 days ago -> keeps 1 weekly, expires the duplicate
            new("w7-mon", new DateTime(2026, 9, 28, 10, 0, 0, DateTimeKind.Utc), Pinned: false),
            new("w7-wed", new DateTime(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc), Pinned: false),
        };

        var (keep, expire) = BackupRetentionPolicy.Evaluate(snaps, now);

        Assert.Contains("h1-new", keep);
        Assert.Contains("h5", keep);
        Assert.Contains("d5-new", keep);
        Assert.Contains("d5-pinned", keep);
        Assert.Contains("w7-wed", keep);

        Assert.Contains("h1-old", expire);
        Assert.Contains("d5-old", expire);
        Assert.Contains("w7-mon", expire);
    }
}
