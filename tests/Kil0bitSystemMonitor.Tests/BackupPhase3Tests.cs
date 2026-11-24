using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Pad;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.Localization;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BackupPhase3Tests : IDisposable
{
    private const string InitialPassphrase = "phase3-initial-passphrase-2026";
    private const string RotatedPassphrase = "phase3-rotated-passphrase-9999";

    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _vaultDir;
    private readonly string _restoredDir;
    private readonly string _dpapiDir;
    private readonly string _micaDir;
    private readonly string _historyFile;

    public BackupPhase3Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaBackupPhase3-" + Guid.NewGuid().ToString("N"));
        _sourceDir = Path.Combine(_tempRoot, "source");
        _vaultDir = Path.Combine(_tempRoot, "vault");
        _restoredDir = Path.Combine(_tempRoot, "restored");
        _dpapiDir = Path.Combine(_tempRoot, "dpapi");
        _micaDir = Path.Combine(_tempRoot, "micastats");
        _historyFile = Path.Combine(_tempRoot, "runs.json");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_micaDir);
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

    private BackupEnvironmentProbes CreateProbes(IBackupVolumeLookup? volumeLookup = null) => new(
        IsFullscreenActive: () => false,
        IsMeetingActive: () => false,
        ReadBattery: () => (false, 100),
        PreBackupFlush: () => { },
        MicaStatsDataDir: _micaDir,
        DpapiKeyDir: _dpapiDir,
        RunHistoryFilePath: _historyFile,
        VolumeLookup: volumeLookup);

    [Fact]
    public async Task passphrase_rotation_rewraps_header_without_reencrypting_packs_and_preserves_disaster_recovery()
    {
        var cfg = new AppConfig
        {
            BackupVaultPath = _vaultDir,
            BackupIncludeMicaStats = false,
            BackupCustomFolders = [_sourceDir],
        };

        string docPath = Path.Combine(_sourceDir, "contract.md");
        await File.WriteAllTextAsync(docPath, "Confidential contract v1 — สัญญาฉบับที่ 1");

        string packFilePath;
        byte[] originalPackBytes;

        using (var service = new BackupService(cfg, CreateProbes()))
        {
            var repo = service.InitializeNewVault(_vaultDir, InitialPassphrase, kdfIterations: 10_000);
            var run = await repo.RunBackupAsync(service.BuildConfiguredSources(), label: "BeforeRotate");
            Assert.Equal("Succeeded", run.Status);

            packFilePath = Directory.EnumerateFiles(Path.Combine(_vaultDir, "packs"), "*.pack", SearchOption.AllDirectories).Single();
            originalPackBytes = await File.ReadAllBytesAsync(packFilePath);

            // Wrong current passphrase must be rejected.
            Assert.False(service.TryRotatePassphrase(RotatedPassphrase, "wrong-current-passphrase", kdfIterations: 12_000));

            // Correct current passphrase rotates repo.json in O(1) without touching packfiles.
            string oldSalt = repo.Header.SaltHex;
            Assert.True(service.TryRotatePassphrase(RotatedPassphrase, InitialPassphrase, kdfIterations: 12_000));
            Assert.NotEqual(oldSalt, repo.Header.SaltHex);
            Assert.Equal(12_000, repo.Header.KdfIterations);
            Assert.Equal(originalPackBytes, await File.ReadAllBytesAsync(packFilePath));
        }

        // Simulate a brand-new PC (empty DPAPI folder): old passphrase fails, rotated passphrase unlocks & restores!
        string newPcDpapi = Path.Combine(_tempRoot, "new-pc-dpapi");
        using (var newPcService = new BackupService(cfg, CreateProbes() with { DpapiKeyDir = newPcDpapi }))
        {
            Assert.Equal(BackupVaultState.LockedNeedsPassphrase, newPcService.GetVaultState());
            Assert.False(newPcService.TryUnlockWithPassphrase(_vaultDir, InitialPassphrase));
            Assert.True(newPcService.TryUnlockWithPassphrase(_vaultDir, RotatedPassphrase));
            Assert.Equal(BackupVaultState.Ready, newPcService.GetVaultState());

            var repo = newPcService.TryEnsureRepositoryUnlocked()!;
            var snap = Assert.Single(repo.ListSnapshots(forceReload: true));
            Assert.Equal(1, repo.RestoreSnapshotToDirectory(snap, _restoredDir));

            string restoredDoc = Directory.EnumerateFiles(_restoredDir, "contract.md", SearchOption.AllDirectories).Single();
            Assert.Equal("Confidential contract v1 — สัญญาฉบับที่ 1", await File.ReadAllTextAsync(restoredDoc));
        }
    }

    [Fact]
    public void recovery_kit_html_includes_vault_and_s3_metadata_and_never_leaks_secrets()
    {
        const string secretPass = "ultra-secret-passphrase-do-not-print";
        var cfg = new AppConfig
        {
            BackupVaultPath = _vaultDir,
            BackupVaultVolumeId = @"\\?\volume{11223344-5566-7788-99aa-bbccddeeff00}\",
            BackupOffsiteEnabled = true,
            BackupS3EndpointUrl = "https://acct99.r2.cloudflarestorage.com",
            BackupS3Bucket = "family-vault",
            BackupS3Region = "auto",
            BackupS3Prefix = "workstation<1>",
            BackupS3AccessKeyId = "AKIAEXAMPLE123",
        };

        var fakeLookup = new FakeBackupVolumeLookup(
            volumeIdForAnyPath: @"\\?\volume{11223344-5566-7788-99aa-bbccddeeff00}\",
            mountedRoots: [],
            volumeLabel: "Samsung T7 Shield");

        using var service = new BackupService(cfg, CreateProbes(fakeLookup));
        var repo = service.InitializeNewVault(_vaultDir, secretPass, kdfIterations: 10_000);

        string? html = service.BuildRecoveryKitHtml(new DateTime(2026, 11, 24, 6, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(html);
        Assert.Contains(repo.Header.RepoId, html, StringComparison.Ordinal);
        Assert.Contains("Samsung T7 Shield", html, StringComparison.Ordinal);
        Assert.Contains("https://acct99.r2.cloudflarestorage.com", html, StringComparison.Ordinal);
        Assert.Contains("family-vault", html, StringComparison.Ordinal);
        Assert.Contains("workstation&lt;1&gt;", html, StringComparison.Ordinal); // HTML-encoded!
        Assert.DoesNotContain(secretPass, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task usb_volume_guid_remaps_drive_letter_and_auto_resumes_overdue_backup_on_arrival()
    {
        const string usbVolGuid = @"\\?\volume{deadbeef-1234-5678-9abc-def012345678}\";

        // Simulate external USB drive mounted at _remountedRoot ("Backups\MicaVault.vault"),
        // while AppConfig originally pointed to an unmounted drive letter "Z:\Backups\MicaVault.vault"
        // (or Q:\ if Z:\ happens to exist).
        char offlineDrive = Enumerable.Range('Q', 10)
            .Select(c => (char)c)
            .First(c => !Directory.Exists($"{c}:\\"));

        string remountedDriveRoot = Path.Combine(_tempRoot, "remounted-usb-drive");
        string remountedVaultPath = Path.Combine(remountedDriveRoot, "Backups", "MicaVault.vault");
        Directory.CreateDirectory(Path.GetDirectoryName(remountedVaultPath)!);

        var fakeLookup = new FakeBackupVolumeLookup(
            volumeIdForAnyPath: usbVolGuid,
            mountedRoots: [remountedDriveRoot],
            volumeLabel: "PortableSSD");

        var cfg = new AppConfig
        {
            BackupEnabled = true,
            BackupAutoResumeOnDriveArrival = true,
            BackupIntervalMinutes = 15,
            BackupVaultPath = remountedVaultPath,
            BackupIncludeMicaStats = false,
            BackupCustomFolders = [_sourceDir],
        };

        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "notes.txt"), "USB plug-and-go v1");

        // 1. Initialize vault on the USB drive while mounted, capturing Volume GUID + local DPAPI slot.
        using (var initService = new BackupService(cfg, CreateProbes(fakeLookup)))
        {
            initService.InitializeNewVault(remountedVaultPath, InitialPassphrase, kdfIterations: 10_000);
            Assert.Equal(usbVolGuid, cfg.BackupVaultVolumeId);
        }

        // 2. Simulate that previously the drive was assigned offlineDrive:\Backups\MicaVault.vault,
        //    and the user just plugged the USB SSD back in (now mounted at remountedDriveRoot)!
        cfg.BackupVaultPath = $"{offlineDrive}:\\Backups\\MicaVault.vault";

        using (var resumeService = new BackupService(cfg, CreateProbes(fakeLookup)))
        {
            var run = await resumeService.NotifyVolumeArrivedAsync();
            Assert.NotNull(run);
            Assert.Equal("Succeeded", run!.Status);
            Assert.Equal(Path.GetFullPath(remountedVaultPath), cfg.BackupVaultPath);
            Assert.Single(resumeService.ListSnapshots(forceReload: true));
        }
    }

    [Fact]
    public async Task micabackupignore_excludes_patterns_only_within_its_own_directory_subtree()
    {
        string projA = Path.Combine(_sourceDir, "ProjectA");
        string projADist = Path.Combine(projA, "dist");
        string projASrc = Path.Combine(projA, "src");
        string projB = Path.Combine(_sourceDir, "ProjectB");
        string projBDist = Path.Combine(projB, "dist");

        Directory.CreateDirectory(projADist);
        Directory.CreateDirectory(projASrc);
        Directory.CreateDirectory(projBDist);

        await File.WriteAllTextAsync(Path.Combine(projA, BackupExclusions.IgnoreFileName),
            "# Subtree ignore rules for ProjectA\n*.log\nsecret.env\ndist/\n");
        await File.WriteAllTextAsync(Path.Combine(projA, "debug.log"), "ignored log");
        await File.WriteAllTextAsync(Path.Combine(projA, "secret.env"), "API_KEY=hidden");
        await File.WriteAllTextAsync(Path.Combine(projADist, "bundle.js"), "ignored build output");
        await File.WriteAllTextAsync(Path.Combine(projASrc, "Program.cs"), "public class Program {}");

        // Sibling ProjectB has no .micabackupignore — its .log and dist/ must still be backed up!
        await File.WriteAllTextAsync(Path.Combine(projB, "audit.log"), "keep sibling log");
        await File.WriteAllTextAsync(Path.Combine(projBDist, "release.js"), "keep sibling dist");

        var cfg = new AppConfig
        {
            BackupVaultPath = _vaultDir,
            BackupIncludeMicaStats = false,
            BackupCustomFolders = [_sourceDir],
        };

        using var service = new BackupService(cfg, CreateProbes());
        var repo = service.InitializeNewVault(_vaultDir, InitialPassphrase, kdfIterations: 10_000);
        var run = await repo.RunBackupAsync(service.BuildConfiguredSources(), label: "IgnoreTest");
        Assert.Equal("Succeeded", run.Status);

        var snap = Assert.Single(repo.ListSnapshots(forceReload: true));
        string[] backedUpPaths = snap.Files.Select(f => f.RelativePath).OrderBy(p => p, StringComparer.Ordinal).ToArray();

        Assert.Contains("ProjectA/.micabackupignore", backedUpPaths);
        Assert.Contains("ProjectA/src/Program.cs", backedUpPaths);
        Assert.Contains("ProjectB/audit.log", backedUpPaths);
        Assert.Contains("ProjectB/dist/release.js", backedUpPaths);

        Assert.DoesNotContain("ProjectA/debug.log", backedUpPaths);
        Assert.DoesNotContain("ProjectA/secret.env", backedUpPaths);
        Assert.DoesNotContain("ProjectA/dist/bundle.js", backedUpPaths);
    }

    [Fact]
    public void micapad_history_pane_exposes_theme_safe_time_machine_action() => UiThread.Run(() =>
    {
        var pane = new HistoryPane();
        Assert.Equal(Visibility.Visible, pane.TimeMachineButton.Visibility);
        Assert.Equal("\uE81C", ButtonIcon.GetGlyph(pane.TimeMachineButton));
        Assert.False(string.IsNullOrWhiteSpace(UiText.Tr("Browse older encrypted vault snapshots in Time Machine")));
    });

    private sealed class FakeBackupVolumeLookup(
        string? volumeIdForAnyPath,
        IReadOnlyList<string> mountedRoots,
        string? volumeLabel = null) : IBackupVolumeLookup
    {
        public string? TryGetVolumeId(string path) => volumeIdForAnyPath;
        public IReadOnlyList<string> GetMountedDriveRoots() => mountedRoots;
        public string? TryGetVolumeLabel(string path) => volumeLabel;
    }
}
