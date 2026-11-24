using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>
/// Stored unencrypted as <c>repo.json</c> at the root of a backup vault. Holds the wrapped
/// master keys so any PC with the recovery passphrase can unlock and restore the vault.
/// </summary>
public sealed record BackupRepoHeader(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("repoId")] string RepoId,
    [property: JsonPropertyName("createdUtc")] DateTime CreatedUtc,
    [property: JsonPropertyName("kdfIterations")] int KdfIterations,
    [property: JsonPropertyName("saltHex")] string SaltHex,
    [property: JsonPropertyName("wrappedKeysHex")] string WrappedKeysHex);

/// <summary>
/// Dual-slot cryptographic engine for MicaStats Time Machine vaults:
/// <list type="bullet">
/// <item>Slot 1 (portable <c>repo.json</c>): PBKDF2-SHA256 + AES-256-GCM wrapping of the 256-bit Master Key and 256-bit Chunk MAC Key.</item>
/// <item>Slot 2 (local convenience): Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) key file so scheduled hourly backups run without prompting.</item>
/// <item>Payload AEAD: AES-256-GCM with versioned 6-byte header AAD (<c>FF 4D 56 42 01 &lt;flags&gt;</c>) and selective Brotli compression.</item>
/// </list>
/// </summary>
public sealed class BackupVaultKeys : IDisposable
{
    public const int DefaultKdfIterations = 600_000;
    public const int MaxBlobPlainBytes = 64 * 1024 * 1024;

    private const int KeyBytes = 32;
    private const int CombinedKeyBytes = 64; // MasterKey (32) + ChunkMacKey (32)
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const byte FlagCompressed = 0x01;

    // FF 4D 56 42 ("MVB") | version 01 | flags (00 raw, 01 brotli)
    private static readonly byte[] MagicPrefix = [0xFF, 0x4D, 0x56, 0x42, 0x01];

    private readonly byte[] _masterKey;
    private readonly byte[] _macKey;
    private bool _disposed;

    public string RepoId { get; }

    private BackupVaultKeys(string repoId, ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> macKey)
    {
        RepoId = repoId;
        _masterKey = masterKey.ToArray();
        _macKey = macKey.ToArray();
    }

    public static string DefaultDpapiDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicaStats", "BackupKeys");

    /// <summary>Creates a brand-new vault header wrapped under <paramref name="passphrase"/> and optionally saves the local DPAPI slot.</summary>
    public static (BackupRepoHeader Header, BackupVaultKeys Keys) CreateNew(
        string passphrase,
        string? dpapiDirectory = null,
        int kdfIterations = DefaultKdfIterations)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new ArgumentException("A recovery passphrase is required to protect the backup vault.", nameof(passphrase));
        if (kdfIterations < 10_000)
            throw new ArgumentOutOfRangeException(nameof(kdfIterations));

        Span<byte> idBytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(idBytes);
        string repoId = Convert.ToHexString(idBytes).ToLowerInvariant();

        Span<byte> combined = stackalloc byte[CombinedKeyBytes];
        RandomNumberGenerator.Fill(combined);

        Span<byte> salt = stackalloc byte[32];
        RandomNumberGenerator.Fill(salt);

        byte[] wrapped = WrapKeyMaterial(repoId, passphrase, salt, kdfIterations, combined);
        var header = new BackupRepoHeader(
            Version: 1,
            RepoId: repoId,
            CreatedUtc: DateTime.UtcNow,
            KdfIterations: kdfIterations,
            SaltHex: Convert.ToHexString(salt).ToLowerInvariant(),
            WrappedKeysHex: Convert.ToHexString(wrapped).ToLowerInvariant());

        if (!string.IsNullOrWhiteSpace(dpapiDirectory))
        {
            SaveLocalDpapiSlot(repoId, combined, dpapiDirectory);
        }

        var keys = new BackupVaultKeys(repoId, combined[..KeyBytes], combined[KeyBytes..]);
        CryptographicOperations.ZeroMemory(combined);
        return (header, keys);
    }

    /// <summary>Unlocks a vault using the portable passphrase (works on any PC, including after total machine loss).</summary>
    public static bool TryUnlockWithPassphrase(
        BackupRepoHeader header,
        string passphrase,
        out BackupVaultKeys? keys,
        string? saveDpapiDirectory = null)
    {
        keys = null;
        if (header is null || header.Version != 1 || string.IsNullOrEmpty(passphrase) || header.KdfIterations < 10_000)
            return false;

        byte[] salt;
        byte[] wrapped;
        try
        {
            salt = Convert.FromHexString(header.SaltHex);
            wrapped = Convert.FromHexString(header.WrappedKeysHex);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length != 32 || wrapped.Length != NonceBytes + CombinedKeyBytes + TagBytes)
            return false;

        Span<byte> wrappingKey = stackalloc byte[KeyBytes];
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            wrappingKey,
            header.KdfIterations,
            HashAlgorithmName.SHA256);

        Span<byte> combined = stackalloc byte[CombinedKeyBytes];
        byte[] aad = EnvelopeAad(header.RepoId);
        try
        {
            using var aes = new AesGcm(wrappingKey, TagBytes);
            aes.Decrypt(
                wrapped.AsSpan(0, NonceBytes),
                wrapped.AsSpan(NonceBytes, CombinedKeyBytes),
                wrapped.AsSpan(NonceBytes + CombinedKeyBytes, TagBytes),
                combined,
                aad);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
            CryptographicOperations.ZeroMemory(combined);
            return false;
        }

        CryptographicOperations.ZeroMemory(wrappingKey);

        if (!string.IsNullOrWhiteSpace(saveDpapiDirectory))
        {
            SaveLocalDpapiSlot(header.RepoId, combined, saveDpapiDirectory);
        }

        keys = new BackupVaultKeys(header.RepoId, combined[..KeyBytes], combined[KeyBytes..]);
        CryptographicOperations.ZeroMemory(combined);
        return true;
    }

    /// <summary>Unlocks a vault silently using this Windows user's local DPAPI key file.</summary>
    public static bool TryUnlockWithLocalDpapi(BackupRepoHeader header, string dpapiDirectory, out BackupVaultKeys? keys)
    {
        keys = null;
        if (header is null || header.Version != 1 || string.IsNullOrWhiteSpace(dpapiDirectory))
            return false;

        string path = LocalKeyPath(dpapiDirectory, header.RepoId);
        if (!File.Exists(path)) return false;

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(path);
            byte[] combined = ProtectedData.Unprotect(
                protectedBytes,
                Encoding.UTF8.GetBytes("MicaVault.DPAPI.v1:" + header.RepoId),
                DataProtectionScope.CurrentUser);

            if (combined.Length != CombinedKeyBytes)
            {
                CryptographicOperations.ZeroMemory(combined);
                return false;
            }

            keys = new BackupVaultKeys(header.RepoId, combined.AsSpan(0, KeyBytes), combined.AsSpan(KeyBytes, KeyBytes));
            CryptographicOperations.ZeroMemory(combined);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool HasLocalDpapiSlot(string repoId, string dpapiDirectory) =>
        !string.IsNullOrWhiteSpace(repoId) &&
        !string.IsNullOrWhiteSpace(dpapiDirectory) &&
        File.Exists(LocalKeyPath(dpapiDirectory, repoId));

    /// <summary>
    /// Re-wraps the already-unlocked master and MAC keys under a new recovery passphrase with a fresh 32-byte salt,
    /// rotating <c>repo.json</c> in O(1) without re-encrypting existing packfiles or snapshots.
    /// </summary>
    public BackupRepoHeader RewrapHeader(BackupRepoHeader currentHeader, string newPassphrase, int? kdfIterations = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(currentHeader);
        if (string.IsNullOrWhiteSpace(newPassphrase))
            throw new ArgumentException("A non-empty recovery passphrase is required.", nameof(newPassphrase));

        int iterations = kdfIterations ?? currentHeader.KdfIterations;
        if (iterations < 10_000)
            throw new ArgumentOutOfRangeException(nameof(kdfIterations));

        Span<byte> combined = stackalloc byte[CombinedKeyBytes];
        _masterKey.CopyTo(combined[..KeyBytes]);
        _macKey.CopyTo(combined[KeyBytes..]);

        Span<byte> salt = stackalloc byte[32];
        RandomNumberGenerator.Fill(salt);

        byte[] wrapped = WrapKeyMaterial(RepoId, newPassphrase, salt, iterations, combined);
        CryptographicOperations.ZeroMemory(combined);

        return currentHeader with
        {
            KdfIterations = iterations,
            SaltHex = Convert.ToHexString(salt).ToLowerInvariant(),
            WrappedKeysHex = Convert.ToHexString(wrapped).ToLowerInvariant(),
        };
    }

    /// <summary>Keyed HMAC-SHA256 content identifier (64 lowercase hex chars).</summary>
    public string ComputeChunkId(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_macKey, plaintext, mac);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>Compresses (when beneficial) and encrypts a chunk or manifest under AES-256-GCM.</summary>
    public byte[] EncryptBlob(ReadOnlySpan<byte> plain, bool allowCompress = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (plain.Length > MaxBlobPlainBytes)
            throw new ArgumentOutOfRangeException(nameof(plain), "Blob exceeds maximum allowed plaintext size.");

        byte[]? compressedBuffer = null;
        ReadOnlySpan<byte> payload = plain;
        byte flags = 0;

        if (allowCompress && plain.Length >= 128 && LooksCompressible(plain))
        {
            compressedBuffer = TryBrotliCompress(plain);
            if (compressedBuffer != null && compressedBuffer.Length + 16 < plain.Length)
            {
                payload = compressedBuffer;
                flags = FlagCompressed;
            }
        }

        const int headerLen = 6;
        byte[] packet = new byte[headerLen + NonceBytes + payload.Length + TagBytes];
        MagicPrefix.CopyTo(packet, 0);
        packet[5] = flags;

        Span<byte> nonce = packet.AsSpan(headerLen, NonceBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_masterKey, TagBytes);
        aes.Encrypt(
            nonce,
            payload,
            packet.AsSpan(headerLen + NonceBytes, payload.Length),
            packet.AsSpan(packet.Length - TagBytes, TagBytes),
            packet.AsSpan(0, headerLen));

        return packet;
    }

    /// <summary>Verifies the AES-256-GCM authentication tag and header AAD, then decompresses if needed.</summary>
    public bool TryDecryptBlob(ReadOnlySpan<byte> packet, out byte[] plain)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        plain = Array.Empty<byte>();
        const int headerLen = 6;
        if (packet.Length < headerLen + NonceBytes + TagBytes) return false;
        if (!packet[..MagicPrefix.Length].SequenceEqual(MagicPrefix)) return false;

        byte flags = packet[5];
        if ((flags & ~FlagCompressed) != 0) return false;

        int cipherLen = packet.Length - headerLen - NonceBytes - TagBytes;
        byte[] decrypted = new byte[cipherLen];
        try
        {
            using var aes = new AesGcm(_masterKey, TagBytes);
            aes.Decrypt(
                packet.Slice(headerLen, NonceBytes),
                packet.Slice(headerLen + NonceBytes, cipherLen),
                packet.Slice(packet.Length - TagBytes, TagBytes),
                decrypted,
                packet[..headerLen]);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(decrypted);
            return false;
        }

        if ((flags & FlagCompressed) == 0)
        {
            plain = decrypted;
            return true;
        }

        try
        {
            using var input = new MemoryStream(decrypted, writable: false);
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buf = new byte[32 * 1024];
            int total = 0;
            int read;
            while ((read = brotli.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxBlobPlainBytes)
                {
                    CryptographicOperations.ZeroMemory(decrypted);
                    return false;
                }
                output.Write(buf, 0, read);
            }
            CryptographicOperations.ZeroMemory(decrypted);
            plain = output.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            CryptographicOperations.ZeroMemory(decrypted);
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_masterKey);
        CryptographicOperations.ZeroMemory(_macKey);
    }

    private static byte[] WrapKeyMaterial(
        string repoId,
        string passphrase,
        ReadOnlySpan<byte> salt,
        int iterations,
        ReadOnlySpan<byte> combinedKeys)
    {
        Span<byte> wrappingKey = stackalloc byte[KeyBytes];
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            wrappingKey,
            iterations,
            HashAlgorithmName.SHA256);

        byte[] output = new byte[NonceBytes + CombinedKeyBytes + TagBytes];
        Span<byte> nonce = output.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(wrappingKey, TagBytes);
        aes.Encrypt(
            nonce,
            combinedKeys,
            output.AsSpan(NonceBytes, CombinedKeyBytes),
            output.AsSpan(NonceBytes + CombinedKeyBytes, TagBytes),
            EnvelopeAad(repoId));

        CryptographicOperations.ZeroMemory(wrappingKey);
        return output;
    }

    private static void SaveLocalDpapiSlot(string repoId, ReadOnlySpan<byte> combinedKeys, string dpapiDirectory)
    {
        try
        {
            Directory.CreateDirectory(dpapiDirectory);
            byte[] protectedBytes = ProtectedData.Protect(
                combinedKeys.ToArray(),
                Encoding.UTF8.GetBytes("MicaVault.DPAPI.v1:" + repoId),
                DataProtectionScope.CurrentUser);

            string target = LocalKeyPath(dpapiDirectory, repoId);
            string temp = target + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, target, overwrite: true);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // Local auto-unlock is a convenience slot; passphrase unlock remains intact.
        }
    }

    private static string LocalKeyPath(string dpapiDirectory, string repoId)
    {
        string safeId = string.Concat(repoId.Where(Uri.IsHexDigit));
        return Path.Combine(dpapiDirectory, safeId + ".dpapi");
    }

    private static byte[] EnvelopeAad(string repoId) =>
        Encoding.UTF8.GetBytes("MicaVault.Repo.v1:" + repoId);

    /// <summary>Skips spending CPU on already-encrypted MicaPad (.mpe) or high-entropy compressed headers.</summary>
    private static bool LooksCompressible(ReadOnlySpan<byte> data)
    {
        // MicaPad StoreCipher magic FF 4D 50 45 is already AES-GCM ciphertext.
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0x4D && data[2] == 0x50 && data[3] == 0x45)
            return false;

        int sampleLen = Math.Min(data.Length, 2048);
        if (sampleLen < 256) return true;

        Span<int> counts = stackalloc int[256];
        for (int i = 0; i < sampleLen; i++) counts[data[i]]++;

        int distinct = 0;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] > 0) distinct++;
        }

        // Uniform random / encrypted / compressed streams hit almost all byte values in 2 KB.
        return distinct < 248;
    }

    private static byte[]? TryBrotliCompress(ReadOnlySpan<byte> plain)
    {
        byte[] output = new byte[BrotliEncoder.GetMaxCompressedLength(plain.Length)];
        if (!BrotliEncoder.TryCompress(plain, output, out int bytesWritten, quality: 1, window: 20))
            return null;
        return output.AsSpan(0, bytesWritten).ToArray();
    }
}
