using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai;
using Kil0bitSystemMonitor.Services.Ai.Tools;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.History;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BackupPhase2Tests : IDisposable
{
    private const string Passphrase = "phase2-recovery-passphrase-2026";

    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _vaultDir;
    private readonly string _pulledVaultDir;
    private readonly string _restoredDir;
    private readonly string _dpapiDir;
    private readonly string _micaDir;
    private readonly string _historyFile;
    private readonly string _secretsFile;

    public BackupPhase2Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaBackupPhase2-" + Guid.NewGuid().ToString("N"));
        _sourceDir = Path.Combine(_tempRoot, "source");
        _vaultDir = Path.Combine(_tempRoot, "vault");
        _pulledVaultDir = Path.Combine(_tempRoot, "pulled-vault");
        _restoredDir = Path.Combine(_tempRoot, "restored");
        _dpapiDir = Path.Combine(_tempRoot, "dpapi");
        _micaDir = Path.Combine(_tempRoot, "micastats");
        _historyFile = Path.Combine(_tempRoot, "runs.json");
        _secretsFile = Path.Combine(_tempRoot, "secrets.bin");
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

    private BackupEnvironmentProbes CreateProbes() => new(
        IsFullscreenActive: () => false,
        IsMeetingActive: () => false,
        ReadBattery: () => (false, 100),
        PreBackupFlush: () => { },
        MicaStatsDataDir: _micaDir,
        DpapiKeyDir: _dpapiDir,
        RunHistoryFilePath: _historyFile);

    [Fact]
    public async Task s3_offsite_sync_uploads_encrypted_vault_in_safe_order_and_pulls_for_disaster_recovery()
    {
        var fakeS3 = new InMemoryS3Handler("my-vault-bucket");
        var secrets = new SecretStore(_secretsFile);
        secrets.Set(SecretNames.BackupS3SecretKey, "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");

        var cfg = new AppConfig
        {
            BackupVaultPath = _vaultDir,
            BackupIncludeMicaStats = false,
            BackupIncludeDocuments = false,
            BackupIncludeDesktop = false,
            BackupIncludePictures = false,
            BackupCustomFolders = [_sourceDir],
            BackupOffsiteEnabled = true,
            BackupS3EndpointUrl = "https://acct123.r2.cloudflarestorage.com",
            BackupS3Bucket = "my-vault-bucket",
            BackupS3Region = "auto",
            BackupS3Prefix = "pc-main",
            BackupS3AccessKeyId = "AKIAIOSFODNN7EXAMPLE",
        };

        string notePath = Path.Combine(_sourceDir, "architecture.md");
        await File.WriteAllTextAsync(notePath, "# Offsite 3-2-1 Backup\nภาษาไทย + AES-256-GCM!\n");

        using (var service = new BackupService(cfg, CreateProbes()))
        {
            var repo = service.InitializeNewVault(_vaultDir, Passphrase, kdfIterations: 10_000);
            var run = await repo.RunBackupAsync(service.BuildConfiguredSources(), label: "S3-V1");
            Assert.Equal("Succeeded", run.Status);

            var (testOk, testMsg) = await service.TestS3ConnectionAsync(secrets, fakeS3);
            Assert.True(testOk, testMsg);

            // Push 1: uploads pack, index, snapshot, and repo.json last.
            var sync1 = await service.SyncVaultToS3Async(secrets, fakeS3);
            Assert.True(sync1.Succeeded, sync1.Error);
            Assert.True(sync1.FilesUploaded >= 4);
            Assert.Equal("pc-main/repo.json", fakeS3.PutOrder.Last());
            Assert.All(fakeS3.AuthHeaders, h => Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/", h, StringComparison.Ordinal));

            // Push 2 with no changes: 0 files re-uploaded (idempotent incremental sync!).
            var sync2 = await service.SyncVaultToS3Async(secrets, fakeS3);
            Assert.True(sync2.Succeeded, sync2.Error);
            Assert.Equal(0, sync2.FilesUploaded);
        }

        // Disaster recovery onto a brand-new PC (no local vault, no local DPAPI keys):
        // Pull from S3, unlock with recovery passphrase, and verify full file restoration!
        string newPcDpapi = Path.Combine(_tempRoot, "new-pc-dpapi");
        var recoveryProbes = CreateProbes() with { DpapiKeyDir = newPcDpapi };
        using (var recoveryService = new BackupService(cfg, recoveryProbes))
        {
            var pull = await recoveryService.PullVaultFromS3Async(_pulledVaultDir, secrets, fakeS3);
            Assert.True(pull.Succeeded, pull.Error);
            Assert.True(pull.FilesDownloaded >= 4);

            Assert.Equal(BackupVaultState.LockedNeedsPassphrase, recoveryService.GetVaultState());
            Assert.True(recoveryService.TryUnlockWithPassphrase(_pulledVaultDir, Passphrase));
            Assert.Equal(BackupVaultState.Ready, recoveryService.GetVaultState());

            var recoveredRepo = recoveryService.TryEnsureRepositoryUnlocked()!;
            var snap = Assert.Single(recoveredRepo.ListSnapshots(forceReload: true));
            int restoredFiles = recoveredRepo.RestoreSnapshotToDirectory(snap, _restoredDir);
            Assert.Equal(1, restoredFiles);

            string restoredNote = Directory.EnumerateFiles(_restoredDir, "architecture.md", SearchOption.AllDirectories).Single();
            Assert.Equal("# Offsite 3-2-1 Backup\nภาษาไทย + AES-256-GCM!\n", await File.ReadAllTextAsync(restoredNote));
        }
    }

    [Fact]
    public async Task rolling_pack_scrub_detects_bit_rot_and_overdue_flag_tracks_schedule()
    {
        var cfg = new AppConfig
        {
            BackupEnabled = true,
            BackupIntervalMinutes = 60,
            BackupVaultPath = _vaultDir,
            BackupIncludeMicaStats = false,
            BackupCustomFolders = [_sourceDir],
        };

        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "data.txt"), "Important payload for bit-rot scrub check.");
        DateTime snapTime = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

        using var service = new BackupService(cfg, CreateProbes());
        var repo = service.InitializeNewVault(_vaultDir, Passphrase, kdfIterations: 10_000);
        await repo.RunBackupAsync(service.BuildConfiguredSources(), nowUtcOverride: snapTime);

        Assert.False(service.IsBackupOverdue(snapTime.AddHours(2)));
        Assert.True(service.IsBackupOverdue(snapTime.AddHours(26)));

        var (verifiedClean, corruptedClean, _) = repo.VerifyRollingPacks(maxPacks: 1, packCursor: 0);
        Assert.True(verifiedClean >= 1);
        Assert.Equal(0, corruptedClean);

        // Flip a byte inside the encrypted packfile on disk and verify rolling scrub catches it immediately!
        string packFile = Directory.EnumerateFiles(Path.Combine(_vaultDir, "packs"), "*.pack", SearchOption.AllDirectories).Single();
        byte[] rawPack = await File.ReadAllBytesAsync(packFile);
        rawPack[^4] ^= 0xFF;
        await File.WriteAllBytesAsync(packFile, rawPack);

        var (_, corruptedTampered, _) = repo.VerifyRollingPacks(maxPacks: 1, packCursor: 0);
        Assert.True(corruptedTampered >= 1);
    }

    [Fact]
    public async Task ai_and_mcp_backup_tools_respect_opt_in_switches_and_find_deleted_files()
    {
        var cfg = new AppConfig
        {
            BackupEnabled = true,
            BackupVaultPath = _vaultDir,
            BackupIncludeMicaStats = false,
            BackupCustomFolders = [_sourceDir],
            AiBackupInAsk = false,
            AiBackupInMcp = false,
        };

        string keepFile = Path.Combine(_sourceDir, "keep.md");
        string deletedFile = Path.Combine(_sourceDir, "budget-2026.xlsx");
        await File.WriteAllTextAsync(keepFile, "v1");
        await File.WriteAllTextAsync(deletedFile, "spreadsheet-bytes");

        using var service = new BackupService(cfg, CreateProbes());
        var repo = service.InitializeNewVault(_vaultDir, Passphrase, kdfIterations: 10_000);
        await repo.RunBackupAsync(service.BuildConfiguredSources(), label: "Morning", nowUtcOverride: new DateTime(2026, 11, 20, 1, 0, 0, DateTimeKind.Utc));

        File.Delete(deletedFile);
        await File.WriteAllTextAsync(keepFile, "v2-modified");
        await repo.RunBackupAsync(service.BuildConfiguredSources(), label: "Afternoon", nowUtcOverride: new DateTime(2026, 11, 20, 2, 0, 0, DateTimeKind.Utc));

        var offline = new OfflineMicaData(
            new HistoryStore(Path.Combine(_tempRoot, "hist"), () => DateTime.UtcNow, _ => { }),
            Path.Combine(_tempRoot, "reports"),
            () => DateTime.UtcNow);

        var micaTools = new MicaTools(offline, new Redactor(@"C:\Users\Manoi", "Manoi", "DEV-PC"))
        {
            Backups = new BackupAccess(
                new BackupAiTools(() => service, () => cfg),
                () => cfg.AiBackupInAsk,
                () => cfg.AiBackupInMcp),
        };

        // 1. Refused while switches are off:
        JsonNode askRefused = await micaTools.GetBackupStatusForAskAsync();
        Assert.NotNull(askRefused["error"]);
        JsonNode mcpRefused = await micaTools.InvokeAsync(ToolNames.SearchBackupHistory, new JsonObject { ["query"] = "budget" });
        Assert.NotNull(mcpRefused["error"]);

        // 2. Allowed once switches are turned on:
        cfg.AiBackupInAsk = true;
        cfg.AiBackupInMcp = true;

        JsonNode status = await micaTools.GetBackupStatusForAskAsync();
        Assert.Null(status["error"]);
        Assert.Equal("Ready", status["vaultState"]?.GetValue<string>());
        Assert.Equal(2, status["snapshotCount"]?.GetValue<int>());

        JsonNode search = await micaTools.InvokeAsync(ToolNames.SearchBackupHistory, new JsonObject { ["query"] = "budget-2026" });
        Assert.Null(search["error"]);
        var match = Assert.Single(search["matches"]!.AsArray());
        Assert.Equal("budget-2026.xlsx", match!["relativePath"]?.GetValue<string>());
        Assert.Equal("DeletedLater", match["status"]?.GetValue<string>());
    }

    private sealed class InMemoryS3Handler(string expectedBucket) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
        public List<string> PutOrder { get; } = new();
        public List<string> AuthHeaders { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("Authorization", out var auth))
                AuthHeaders.Add(auth.First());

            string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimStart('/');
            string bucketPrefix = expectedBucket + "/";

            if (request.Method == HttpMethod.Get && request.RequestUri.Query.Contains("list-type=2", StringComparison.Ordinal))
            {
                string prefix = string.Empty;
                foreach (string part in request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split('=', 2);
                    if (kv.Length == 2 && kv[0] == "prefix")
                        prefix = Uri.UnescapeDataString(kv[1]);
                }

                var sb = new StringBuilder();
                sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult><IsTruncated>false</IsTruncated>");
                foreach (var kvp in _objects.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!string.IsNullOrEmpty(prefix) && !kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    sb.Append($"<Contents><Key>{System.Security.SecurityElement.Escape(kvp.Key)}</Key><Size>{kvp.Value.Length}</Size></Contents>");
                }
                sb.Append("</ListBucketResult>");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sb.ToString(), Encoding.UTF8, "application/xml"),
                };
            }

            if (!path.StartsWith(bucketPrefix, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            string key = path[bucketPrefix.Length..];

            if (request.Method == HttpMethod.Put)
            {
                byte[] bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                _objects[key] = bytes;
                lock (PutOrder) { PutOrder.Add(key); }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Get)
            {
                if (_objects.TryGetValue(key, out byte[]? data))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(data),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Delete)
            {
                _objects.TryRemove(key, out _);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }
}
