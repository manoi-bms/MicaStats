using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Abstraction over Win32 volume identity queries so external USB drive letter reassignment
/// (e.g. <c>E:\</c> remounted as <c>F:\</c>) can be resolved deterministically in production and tests.
/// </summary>
public interface IBackupVolumeLookup
{
    /// <summary>Returns the normalized Windows Volume GUID (e.g. <c>\\?\volume{...}\</c>) for a local/USB drive root, or <c>null</c> for UNC/offline paths.</summary>
    string? TryGetVolumeId(string path);

    /// <summary>Returns currently mounted ready drive roots (e.g. <c>C:\</c>, <c>D:\</c>, <c>F:\</c>).</summary>
    IReadOnlyList<string> GetMountedDriveRoots();

    /// <summary>Returns the human-readable volume label (e.g. <c>Samsung T7</c>) if available, or <c>null</c>.</summary>
    string? TryGetVolumeLabel(string path);
}

public sealed class WindowsBackupVolumeLookup : IBackupVolumeLookup
{
    public static WindowsBackupVolumeLookup Instance { get; } = new();

    private WindowsBackupVolumeLookup() { }

    public string? TryGetVolumeId(string path)
    {
        if (!BackupVolumeResolver.IsDriveRootPath(path, out string driveRoot, out _))
            return null;

        try
        {
            if (!Directory.Exists(driveRoot))
                return null;

            var sb = new StringBuilder(128);
            if (!GetVolumeNameForVolumeMountPointW(driveRoot, sb, (uint)sb.Capacity))
                return null;

            string raw = sb.ToString().Trim();
            return raw.Length == 0 ? null : NormalizeVolumeId(raw);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> GetMountedDriveRoots()
    {
        var roots = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.IsReady)
                        roots.Add(drive.Name);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return roots;
    }

    public string? TryGetVolumeLabel(string path)
    {
        if (!BackupVolumeResolver.IsDriveRootPath(path, out string driveRoot, out _))
            return null;

        try
        {
            var info = new DriveInfo(driveRoot);
            if (!info.IsReady) return null;
            string label = (info.VolumeLabel ?? string.Empty).Trim();
            return label.Length == 0 ? null : label;
        }
        catch
        {
            return null;
        }
    }

    internal static string NormalizeVolumeId(string volumeId) =>
        (volumeId ?? string.Empty).Trim().ToLowerInvariant();

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        uint cchBufferLength);
}

public static class BackupVolumeResolver
{
    /// <summary>
    /// Parses a standard Windows drive-letter path (<c>E:\Folder\Vault</c>) into its <c>E:\</c> root
    /// and relative remainder (<c>Folder\Vault</c>). Returns <c>false</c> for UNC shares (<c>\\NAS\Share</c>).
    /// </summary>
    public static bool IsDriveRootPath(string? path, out string driveRoot, out string relativeRemainder)
    {
        driveRoot = string.Empty;
        relativeRemainder = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string trimmed = path.Trim();
        if (trimmed.Length < 2 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':')
            return false;

        if (trimmed.Length >= 3 && trimmed[2] != '\\' && trimmed[2] != '/')
            return false;

        driveRoot = char.ToUpperInvariant(trimmed[0]) + ":\\";
        relativeRemainder = trimmed.Length > 3
            ? trimmed[3..].Replace('/', '\\').Trim('\\')
            : string.Empty;
        return true;
    }

    /// <summary>
    /// Resolves the vault folder path, automatically following external USB drives whose drive letter
    /// changed (e.g. <c>E:\MicaVault</c> → <c>F:\MicaVault</c>) when matched by Windows Volume GUID.
    /// </summary>
    public static string? TryResolveRemappedVaultPath(
        string? configuredVaultPath,
        string? expectedVolumeId,
        IBackupVolumeLookup lookup,
        string? expectedRepoId = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (string.IsNullOrWhiteSpace(configuredVaultPath))
            return null;

        // Fast path: configured path is currently online and holds a vault.
        if (BackupRepository.HasVaultAt(configuredVaultPath))
        {
            if (!string.IsNullOrWhiteSpace(expectedRepoId))
            {
                var hdr = BackupRepository.ReadHeader(configuredVaultPath);
                if (hdr == null || !string.Equals(hdr.RepoId, expectedRepoId, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return Path.GetFullPath(configuredVaultPath);
        }

        // Remap path: configured drive root is offline or moved, check mounted drives by Volume GUID.
        if (string.IsNullOrWhiteSpace(expectedVolumeId) ||
            !IsDriveRootPath(configuredVaultPath, out _, out string remainder))
        {
            return null;
        }

        string normalizedExpected = WindowsBackupVolumeLookup.NormalizeVolumeId(expectedVolumeId);
        foreach (string candidateRoot in lookup.GetMountedDriveRoots())
        {
            string? candidateVol = lookup.TryGetVolumeId(candidateRoot);
            if (string.IsNullOrWhiteSpace(candidateVol))
                continue;

            if (!string.Equals(WindowsBackupVolumeLookup.NormalizeVolumeId(candidateVol), normalizedExpected, StringComparison.Ordinal))
                continue;

            string candidateVault = string.IsNullOrEmpty(remainder)
                ? candidateRoot
                : Path.Combine(candidateRoot, remainder);

            if (!BackupRepository.HasVaultAt(candidateVault))
                continue;

            if (!string.IsNullOrWhiteSpace(expectedRepoId))
            {
                var hdr = BackupRepository.ReadHeader(candidateVault);
                if (hdr == null || !string.Equals(hdr.RepoId, expectedRepoId, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            return Path.GetFullPath(candidateVault);
        }

        return null;
    }
}
