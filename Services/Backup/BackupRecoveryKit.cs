using System;
using System.Globalization;
using System.Net;
using System.Text;
using Kil0bitSystemMonitor.Models;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Builds a self-contained, printable HTML Recovery Key Kit for a MicaStats Time Machine vault.
/// Deliberately omits plaintext passphrases and S3 secret keys so saving or printing the kit
/// never leaks credentials to disk.
/// </summary>
public static class BackupRecoveryKit
{
    public static string BuildHtml(
        BackupRepoHeader header,
        string vaultPath,
        AppConfig? config = null,
        string? volumeLabel = null,
        DateTime? generatedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(header);

        DateTime nowUtc = (generatedUtc ?? DateTime.UtcNow).ToUniversalTime();
        string createdStamp = header.CreatedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        string generatedStamp = nowUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        string volumeId = config?.BackupVaultVolumeId ?? string.Empty;
        bool hasS3 = config != null &&
                     (!string.IsNullOrWhiteSpace(config.BackupS3EndpointUrl) || !string.IsNullOrWhiteSpace(config.BackupS3Bucket));

        static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

        var sb = new StringBuilder(4096);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <title>MicaStats Time Machine — Recovery Kit</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    body { font-family: 'Sarabun', Tahoma, 'Segoe UI', system-ui, sans-serif; color: #16181d; background: #f6f7f9; margin: 0; padding: 32px; line-height: 1.5; }");
        sb.AppendLine("    .sheet { max-width: 760px; margin: 0 auto; background: #ffffff; border: 1px solid #d8dde6; border-radius: 12px; padding: 32px 36px; box-shadow: 0 2px 10px rgba(0,0,0,0.04); }");
        sb.AppendLine("    h1 { font-size: 22px; margin: 0 0 4px 0; color: #0f172a; }");
        sb.AppendLine("    .sub { color: #475569; font-size: 13.5px; margin-bottom: 22px; }");
        sb.AppendLine("    h2 { font-size: 14px; text-transform: uppercase; letter-spacing: 0.05em; color: #0284c7; margin: 22px 0 10px 0; border-bottom: 1px solid #e2e8f0; padding-bottom: 5px; }");
        sb.AppendLine("    table { width: 100%; border-collapse: collapse; font-size: 13.5px; }");
        sb.AppendLine("    td { padding: 7px 8px; border-bottom: 1px solid #f1f5f9; vertical-align: top; }");
        sb.AppendLine("    td.k { width: 210px; font-weight: 600; color: #334155; }");
        sb.AppendLine("    code { font-family: 'Cascadia Mono', Consolas, monospace; font-size: 12.5px; background: #f1f5f9; padding: 2px 6px; border-radius: 4px; word-break: break-all; }");
        sb.AppendLine("    .passbox { border: 2px dashed #94a3b8; border-radius: 8px; padding: 16px 18px; margin-top: 10px; background: #f8fafc; }");
        sb.AppendLine("    .passline { height: 28px; border-bottom: 1px solid #64748b; margin-top: 10px; }");
        sb.AppendLine("    ol { margin: 8px 0 0 20px; padding: 0; font-size: 13.5px; color: #1e293b; }");
        sb.AppendLine("    li { margin-bottom: 6px; }");
        sb.AppendLine("    .note { font-size: 12.5px; color: #64748b; margin-top: 18px; }");
        sb.AppendLine("    @media print { body { background: #fff; padding: 0; } .sheet { border: none; box-shadow: none; padding: 12px; } }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"sheet\">");
        sb.AppendLine("    <h1>MicaStats Time Machine — Emergency Recovery Kit</h1>");
        sb.AppendLine($"    <div class=\"sub\">Generated {H(generatedStamp)} · Keep this sheet in a safe place or inside your password manager.</div>");

        sb.AppendLine("    <h2>1. Encrypted Vault Identity</h2>");
        sb.AppendLine("    <table>");
        sb.AppendLine($"      <tr><td class=\"k\">Vault ID (RepoId)</td><td><code>{H(header.RepoId)}</code></td></tr>");
        sb.AppendLine($"      <tr><td class=\"k\">Vault Created</td><td>{H(createdStamp)}</td></tr>");
        sb.AppendLine($"      <tr><td class=\"k\">Vault Path</td><td><code>{H(vaultPath)}</code>{(string.IsNullOrWhiteSpace(volumeLabel) ? "" : $" ({H(volumeLabel)})")}</td></tr>");
        if (!string.IsNullOrWhiteSpace(volumeId))
        {
            sb.AppendLine($"      <tr><td class=\"k\">Windows Volume ID</td><td><code>{H(volumeId)}</code></td></tr>");
        }
        sb.AppendLine($"      <tr><td class=\"k\">Cryptography</td><td>AES-256-GCM + Keyed HMAC-SHA256 · PBKDF2-SHA256 ({header.KdfIterations.ToString("N0", CultureInfo.InvariantCulture)} iterations, format v{header.Version})</td></tr>");
        sb.AppendLine("    </table>");

        if (hasS3 && config != null)
        {
            sb.AppendLine("    <h2>2. Offsite S3 Cloud Mirror (3-2-1 Backup)</h2>");
            sb.AppendLine("    <table>");
            sb.AppendLine($"      <tr><td class=\"k\">S3 Endpoint URL</td><td><code>{H(config.BackupS3EndpointUrl)}</code></td></tr>");
            sb.AppendLine($"      <tr><td class=\"k\">Bucket &amp; Region</td><td><code>{H(config.BackupS3Bucket)}</code> · Region: <code>{H(config.BackupS3Region)}</code></td></tr>");
            sb.AppendLine($"      <tr><td class=\"k\">Object Prefix</td><td><code>{H(config.BackupS3Prefix)}</code></td></tr>");
            sb.AppendLine("      <tr><td class=\"k\">Secret Access Key</td><td><em>Not printed for security — retrieve from your cloud console or password manager.</em></td></tr>");
            sb.AppendLine("    </table>");
        }

        sb.AppendLine($"    <h2>{(hasS3 ? "3" : "2")}. Recovery Passphrase</h2>");
        sb.AppendLine("    <div class=\"passbox\">");
        sb.AppendLine("      <strong>Write your Recovery Passphrase by hand after printing (or store in your password manager):</strong>");
        sb.AppendLine("      <div class=\"passline\"></div>");
        sb.AppendLine("      <div class=\"note\" style=\"margin-top:8px;\">MicaStats never writes your plaintext passphrase into this file. Without your recovery passphrase (or this PC's local Windows DPAPI key), AES-256-GCM vault backups cannot be decrypted.</div>");
        sb.AppendLine("    </div>");

        sb.AppendLine($"    <h2>{(hasS3 ? "4" : "3")}. How to Restore on a New PC</h2>");
        sb.AppendLine("    <ol>");
        sb.AppendLine("      <li>Install and open <strong>MicaStats</strong> on the replacement Windows PC, then go to <strong>Settings → Backup (Time Machine)</strong>.</li>");
        sb.AppendLine("      <li><strong>From USB / External Drive / NAS:</strong> Plug in your backup drive, click <strong>Choose folder…</strong>, select the <code>.vault</code> folder above, enter your <strong>Recovery Passphrase</strong>, and click <strong>Unlock vault</strong>.</li>");
        if (hasS3)
        {
            sb.AppendLine("      <li><strong>From Offsite S3 Cloud Mirror:</strong> Enter the S3 Endpoint URL, Bucket, Region, Prefix, Access Key ID, and Secret Access Key in the <em>Offsite S3 / Cloud mirror</em> card, click <strong>Pull vault from cloud…</strong>, then unlock with your <strong>Recovery Passphrase</strong>.</li>");
        }
        sb.AppendLine("      <li>Click <strong>Browse Time Machine…</strong> to inspect snapshots and restore individual files or entire folders.</li>");
        sb.AppendLine("    </ol>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }
}
