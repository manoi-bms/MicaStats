using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Backup;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BareMetalBackupTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly string _tempDir;

    public BareMetalBackupTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MicaBareMetalTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static FakeBareMetalProbe CreateSampleProbe(BareMetalExistingImage? existing = null) => new(
        SystemDriveLetter: "C:",
        MachineName: "WORKSTATION-01",
        Volumes:
        [
            new BareMetalVolumeInfo("C:", "Windows", "NTFS", DriveType.Fixed, 500 * GiB, 360 * GiB), // 140 GiB used
            new BareMetalVolumeInfo("D:", "Projects", "NTFS", DriveType.Fixed, 1000 * GiB, 800 * GiB), // 200 GiB used
            new BareMetalVolumeInfo("E:", "BackupSSD", "NTFS", DriveType.Removable, 2000 * GiB, 1500 * GiB), // 1500 GiB free
            new BareMetalVolumeInfo("F:", "ThumbExFat", "exFAT", DriveType.Removable, 256 * GiB, 240 * GiB),
            new BareMetalVolumeInfo("G:", "TinyNtfs", "NTFS", DriveType.Removable, 32 * GiB, 4 * GiB), // 4 GiB free (< 8 GiB hard floor)
        ],
        ExistingImage: existing);

    [Fact]
    public void validator_blocks_system_drive_exfat_offline_and_low_space_while_accepting_ntfs_and_unc()
    {
        var probe = CreateSampleProbe();

        // 1. Rejects C: (system boot drive)
        var onSystem = BareMetalValidator.Validate(@"C:\Backups", null, probe);
        Assert.False(onSystem.IsValid);
        Assert.Equal(BareMetalValidationError.CannotTargetSystemDrive, onSystem.Error);

        // 2. Rejects exFAT USB drive with clear filesystem explanation
        var onExFat = BareMetalValidator.Validate(@"F:\", null, probe);
        Assert.False(onExFat.IsValid);
        Assert.Equal(BareMetalValidationError.UnsupportedFileSystem, onExFat.Error);
        Assert.Contains("exFAT", onExFat.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Rejects critically full NTFS drive (< 8 GiB free)
        var onTiny = BareMetalValidator.Validate("G:", null, probe);
        Assert.False(onTiny.IsValid);
        Assert.Equal(BareMetalValidationError.InsufficientFreeSpace, onTiny.Error);

        // 4. Normalizes E:\AnySubfolder -> E: and sums C: (140 GiB) + D: (200 GiB) = 340 GiB
        var onNtfs = BareMetalValidator.Validate(@"e:\OldFolder", ["d:\\", "c:"], probe);
        Assert.True(onNtfs.IsValid, onNtfs.Message);
        Assert.Equal("E:", onNtfs.NormalizedTarget);
        Assert.Equal(["D:"], onNtfs.IncludedExtraVolumes);
        Assert.Equal(340 * GiB, onNtfs.EstimatedSourceBytes);
        Assert.Equal(@"E:\WindowsImageBackup\WORKSTATION-01", onNtfs.ImageFolderPreview);

        // 5. Rejects when destination E: is also in extra source volumes
        var overlap = BareMetalValidator.Validate("E:", ["E:"], probe);
        Assert.False(overlap.IsValid);
        Assert.Equal(BareMetalValidationError.TargetIncludedInSources, overlap.Error);

        // 6. Accepts SMB UNC network share
        var onUnc = BareMetalValidator.Validate(@"\\synology-nas\SystemImages\PC01\", ["D:"], probe);
        Assert.True(onUnc.IsValid, onUnc.Message);
        Assert.True(onUnc.IsUncShare);
        Assert.Equal(@"\\synology-nas\SystemImages\PC01", onUnc.NormalizedTarget);
    }

    [Fact]
    public void helper_arguments_enforce_strict_containment_and_build_exact_wbadmin_command_list()
    {
        string id = "0123456789abcdef0123456789abcdef";
        string validStatus = Path.Combine(_tempDir, $"run-{id}.json");
        string validCancel = $"Local\\MicaStats_BareMetal_Cancel_{id}";

        var req = new BareMetalHelperRequest("E:", ["D:"], validStatus, validCancel);
        string[] cli = [.. BareMetalHelperArguments.BuildHelperArgs(req)];

        Assert.True(BareMetalHelperArguments.TryParse(cli, out var parsed, stateDirectoryOverride: _tempDir, systemDriveOverride: "C:"));
        Assert.NotNull(parsed);
        Assert.Equal("E:", parsed!.Target);
        Assert.Equal(["D:"], parsed.ExtraVolumes);

        var wbArgs = BareMetalHelperArguments.BuildWbadminArgs(parsed);
        Assert.Equal(["start", "backup", "-backupTarget:E:", "-allCritical", "-include:D:", "-vssCopy", "-quiet"], wbArgs);

        // Reject path traversal outside state directory:
        string outsideStatus = Path.Combine(Path.GetTempPath(), $"run-{id}.json");
        string[] badPathCli = [BareMetalHelperArguments.Flag, "--target", "E:", "--status-file", outsideStatus, "--cancel-event", validCancel];
        Assert.False(BareMetalHelperArguments.TryParse(badPathCli, out _, stateDirectoryOverride: _tempDir, systemDriveOverride: "C:"));

        // Reject system drive C: even if passed directly to helper CLI:
        string[] badDriveCli = [BareMetalHelperArguments.Flag, "--target", "C:", "--status-file", validStatus, "--cancel-event", validCancel];
        Assert.False(BareMetalHelperArguments.TryParse(badDriveCli, out _, stateDirectoryOverride: _tempDir, systemDriveOverride: "C:"));
    }

    [Fact]
    public void progress_parser_tracks_shadow_copy_volume_percentage_and_verification_stages()
    {
        var s0 = BareMetalStatusSnapshot.Idle;

        var s1 = BareMetalProgressParser.ApplyLine(s0, "Creating a shadow copy of the volumes specified for backup...");
        Assert.Equal(BareMetalStage.CreatingShadowCopy, s1.Stage);
        Assert.True(s1.Percent >= 5.0);

        var s2 = BareMetalProgressParser.ApplyLine(s1, "Summary of backup: Backing up volume Windows(C:), copied (40%).");
        Assert.Equal(BareMetalStage.ImagingVolumes, s2.Stage);
        Assert.Equal("C:", s2.CurrentVolume);
        Assert.InRange(s2.Percent, 43.0, 45.0);

        var s3 = BareMetalProgressParser.ApplyLine(s2, "Verifying backup of EFI System Partition...");
        Assert.Equal(BareMetalStage.Verifying, s3.Stage);
        Assert.Equal("EFI", s3.CurrentVolume);
        Assert.True(s3.Percent >= 96.0);
    }

    [Fact]
    public void settings_panel_binds_bare_metal_card_and_lists_selectable_extra_drives() => UiThread.Run(() =>
    {
        var probe = CreateSampleProbe(new BareMetalExistingImage(
            @"E:\WindowsImageBackup\WORKSTATION-01",
            new DateTime(2026, 11, 24, 8, 0, 0, DateTimeKind.Utc)));

        using var bmService = new BareMetalBackupService(probe, _tempDir);
        var cfg = new AppConfig
        {
            BareMetalTarget = "E:",
            BareMetalExtraVolumes = ["D:"],
        };

        var panel = new BackupSettingsPanel();
        panel.Load(service: null, config: cfg, bareMetal: bmService);

        Assert.True(panel.StartBareMetalButton.IsEnabled);
        Assert.Equal(Visibility.Visible, panel.BareMetalExtraVolumesSection.Visibility);
        Assert.Contains("WORKSTATION-01", panel.BareMetalLastRunText.Text, StringComparison.Ordinal);

        // Selecting D: only (E: is destination and C: is OS, so only F:, G:, D: appear as non-destination/non-OS volumes).
        var selectable = bmService.GetSelectableExtraVolumes("E:");
        Assert.Contains(selectable, v => v.DriveLetter == "D:");
        Assert.DoesNotContain(selectable, v => v.DriveLetter == "C:");
        Assert.DoesNotContain(selectable, v => v.DriveLetter == "E:");
    });

    private sealed record FakeBareMetalProbe(
        string SystemDriveLetter,
        string MachineName,
        IReadOnlyList<BareMetalVolumeInfo> Volumes,
        BareMetalExistingImage? ExistingImage = null) : IBareMetalDriveProbe
    {
        public IReadOnlyList<BareMetalVolumeInfo> GetReadyVolumes() => Volumes;
        public BareMetalExistingImage? TryInspectExistingImage(string normalizedTarget) => ExistingImage;
    }
}
