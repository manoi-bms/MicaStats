using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Kil0bitSystemMonitor.Services.Backup;

/// <summary>Connection settings for zero-knowledge S3-compatible offsite vault replication (R2, B2, S3, MinIO).</summary>
public sealed record BackupS3Options(
    string EndpointUrl,
    string Bucket,
    string Region,
    string Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool? ForcePathStyle = null);

/// <summary>Summary of an incremental vault sync to or from S3-compatible object storage.</summary>
public sealed record BackupOffsiteSyncResult(
    int FilesUploaded,
    int FilesDownloaded,
    int FilesDeletedRemote,
    long BytesTransferred,
    DateTime FinishedUtc,
    string? Error = null)
{
    public bool Succeeded => string.IsNullOrEmpty(Error);
}

/// <summary>
/// Pure .NET 8 S3-compatible replication client using AWS Signature Version 4 (<c>AWS4-HMAC-SHA256</c>).
/// Synchronizes only pre-encrypted vault files (<c>packs/*.pack</c>, <c>index/*.idx</c>,
/// <c>snapshots/*.snap</c>, and <c>repo.json</c>) so plaintext and local DPAPI keys never leave the PC.
/// </summary>
public sealed class S3VaultReplicaClient : IDisposable
{
    private const string EmptySha256Hex = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private readonly BackupS3Options _options;
    private readonly Uri _endpointUri;
    private readonly string _region;
    private readonly string _prefix;
    private readonly bool _usePathStyle;
    private readonly HttpClient _http;
    private readonly Func<DateTime> _utcClock;

    public S3VaultReplicaClient(
        BackupS3Options options,
        HttpMessageHandler? httpHandler = null,
        Func<DateTime>? utcClock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Uri.TryCreate((options.EndpointUrl ?? string.Empty).Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("S3 Endpoint URL must be a valid http:// or https:// URL.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.Bucket))
            throw new ArgumentException("S3 bucket name is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.AccessKeyId))
            throw new ArgumentException("S3 Access Key ID is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.SecretAccessKey))
            throw new ArgumentException("S3 Secret Access Key is required.", nameof(options));

        _options = options;
        _endpointUri = uri;
        _region = string.IsNullOrWhiteSpace(options.Region) ? "auto" : options.Region.Trim();
        _prefix = NormalizeKey(options.Prefix);
        _usePathStyle = options.ForcePathStyle ?? !ShouldDefaultToVirtualHosted(uri, options.Bucket.Trim());
        _utcClock = utcClock ?? (() => DateTime.UtcNow);

        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) }
            : new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, disposeHandler: true)
            {
                Timeout = TimeSpan.FromMinutes(5),
            };
    }

    public void Dispose() => _http.Dispose();

    private static bool ShouldDefaultToVirtualHosted(Uri endpoint, string bucket) =>
        endpoint.Host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) &&
        !bucket.Contains('.', StringComparison.Ordinal);

    /// <summary>Tests S3 credentials and bucket reachability via a bounded <c>ListObjectsV2</c> call.</summary>
    public async Task<(bool Success, int RemoteObjectCount, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var objects = await ListVaultObjectsAsync(ct).ConfigureAwait(false);
            return (true, objects.Count, $"Connected to '{_options.Bucket}' ({objects.Count} vault objects).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    /// <summary>
    /// Incrementally pushes encrypted local vault files to S3 in crash-safe commit order:
    /// <c>packs/*</c> → <c>index/*</c> → <c>snapshots/*</c> → <c>repo.json</c>, then deletes pruned remote objects.
    /// </summary>
    public async Task<BackupOffsiteSyncResult> SyncLocalToRemoteAsync(
        string localVaultPath,
        bool deletePrunedRemote = true,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localVaultPath);
        if (!BackupRepository.HasVaultAt(localVaultPath))
        {
            return new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, "No initialized vault found at local path.");
        }

        try
        {
            onStatus?.Invoke("Listing remote S3 vault objects…");
            Dictionary<string, long> remote = await ListVaultObjectsAsync(ct).ConfigureAwait(false);
            List<(string RelKey, string FullPath, long Length, int Priority)> localFiles = EnumerateSyncableLocalFiles(localVaultPath);

            int uploaded = 0;
            long bytesSent = 0;

            foreach (var file in localFiles.OrderBy(f => f.Priority).ThenBy(f => f.RelKey, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();

                bool immutable = file.RelKey.StartsWith("packs/", StringComparison.Ordinal) ||
                                 file.RelKey.StartsWith("index/", StringComparison.Ordinal);

                if (remote.TryGetValue(file.RelKey, out long remoteSize))
                {
                    if (immutable && remoteSize == file.Length)
                        continue;

                    // Snapshots and repo.json are small; skip if exact byte length matches and not repo.json/pinned change.
                    if (file.RelKey.StartsWith("snapshots/", StringComparison.Ordinal) && remoteSize == file.Length)
                        continue;
                }

                onStatus?.Invoke($"Uploading {file.RelKey}…");
                byte[] bytes = await File.ReadAllBytesAsync(file.FullPath, ct).ConfigureAwait(false);

                // Skip re-uploading repo.json when already identical in size and remote already has it.
                if (file.RelKey == "repo.json" && remote.TryGetValue("repo.json", out long existingVaultLen) && existingVaultLen == bytes.Length)
                    continue;

                await PutVaultObjectAsync(file.RelKey, bytes, ct).ConfigureAwait(false);
                uploaded++;
                bytesSent += bytes.Length;
            }

            int deleted = 0;
            if (deletePrunedRemote)
            {
                var localSet = new HashSet<string>(localFiles.Select(f => f.RelKey), StringComparer.Ordinal);
                // Delete snapshots first, then index/packs so remote stays consistent even if interrupted.
                var toDelete = remote.Keys
                    .Where(k => !localSet.Contains(k) && IsManagedVaultRelativeKey(k))
                    .OrderBy(k => k.StartsWith("snapshots/", StringComparison.Ordinal) ? 0 : 1)
                    .ThenBy(k => k, StringComparer.Ordinal)
                    .ToList();

                foreach (string staleKey in toDelete)
                {
                    ct.ThrowIfCancellationRequested();
                    onStatus?.Invoke($"Removing pruned {staleKey}…");
                    await DeleteVaultObjectAsync(staleKey, ct).ConfigureAwait(false);
                    deleted++;
                }
            }

            return new BackupOffsiteSyncResult(uploaded, 0, deleted, bytesSent, DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, ex.Message);
        }
    }

    /// <summary>
    /// Disaster-recovery pull: downloads all encrypted vault objects (<c>repo.json</c>, <c>packs/*</c>,
    /// <c>index/*</c>, <c>snapshots/*</c>) from S3 into <paramref name="destinationVaultPath"/>.
    /// </summary>
    public async Task<BackupOffsiteSyncResult> PullRemoteToLocalAsync(
        string destinationVaultPath,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationVaultPath);

        try
        {
            Directory.CreateDirectory(destinationVaultPath);
            onStatus?.Invoke("Listing remote S3 vault objects…");
            Dictionary<string, long> remote = await ListVaultObjectsAsync(ct).ConfigureAwait(false);
            if (!remote.ContainsKey("repo.json"))
            {
                return new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, "No repo.json found at the remote S3 prefix.");
            }

            int downloaded = 0;
            long bytesReceived = 0;

            var orderedKeys = remote.Keys
                .Where(IsManagedVaultRelativeKey)
                .OrderBy(k => k == "repo.json" ? 3 : k.StartsWith("snapshots/", StringComparison.Ordinal) ? 2 : 0)
                .ThenBy(k => k, StringComparer.Ordinal)
                .ToList();

            foreach (string relKey in orderedKeys)
            {
                ct.ThrowIfCancellationRequested();
                string localPath = Path.GetFullPath(Path.Combine(destinationVaultPath, relKey.Replace('/', Path.DirectorySeparatorChar)));
                string fullRoot = Path.GetFullPath(destinationVaultPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!localPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (File.Exists(localPath) && new FileInfo(localPath).Length == remote[relKey] && relKey != "repo.json")
                    continue;

                onStatus?.Invoke($"Downloading {relKey}…");
                byte[] data = await GetVaultObjectAsync(relKey, ct).ConfigureAwait(false);
                WriteAtomicFile(localPath, data);
                downloaded++;
                bytesReceived += data.Length;
            }

            return new BackupOffsiteSyncResult(0, downloaded, 0, bytesReceived, DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, ex.Message);
        }
    }

    /// <summary>Lists all objects under the configured vault prefix, returning keys relative to the vault root.</summary>
    public async Task<Dictionary<string, long>> ListVaultObjectsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        string prefixWithSlash = string.IsNullOrEmpty(_prefix) ? string.Empty : _prefix + "/";
        string? continuationToken = null;

        do
        {
            var query = new List<(string Key, string Value)>
            {
                ("list-type", "2"),
            };
            if (!string.IsNullOrEmpty(prefixWithSlash))
                query.Add(("prefix", prefixWithSlash));
            if (!string.IsNullOrEmpty(continuationToken))
                query.Add(("continuation-token", continuationToken));

            using HttpRequestMessage req = CreateSignedRequest(HttpMethod.Get, objectKey: string.Empty, query, payload: Array.Empty<byte>());
            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureS3Success(resp, xml);

            XDocument doc = XDocument.Parse(xml);
            foreach (XElement contents in doc.Descendants().Where(e => e.Name.LocalName == "Contents"))
            {
                string? fullKey = contents.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value;
                string? sizeText = contents.Elements().FirstOrDefault(e => e.Name.LocalName == "Size")?.Value;
                if (string.IsNullOrEmpty(fullKey)) continue;

                string relKey = !string.IsNullOrEmpty(prefixWithSlash) && fullKey.StartsWith(prefixWithSlash, StringComparison.Ordinal)
                    ? fullKey[prefixWithSlash.Length..]
                    : fullKey.TrimStart('/');

                if (string.IsNullOrEmpty(relKey)) continue;
                long size = long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) ? s : 0;
                result[relKey] = size;
            }

            string? isTruncated = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value;
            if (string.Equals(isTruncated, "true", StringComparison.OrdinalIgnoreCase))
            {
                continuationToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            }
            else
            {
                continuationToken = null;
            }
        }
        while (!string.IsNullOrEmpty(continuationToken));

        return result;
    }

    public async Task PutVaultObjectAsync(string relativeVaultKey, byte[] data, CancellationToken ct = default)
    {
        string objectKey = FullObjectKey(relativeVaultKey);
        using HttpRequestMessage req = CreateSignedRequest(HttpMethod.Put, objectKey, Array.Empty<(string, string)>(), data);
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureS3Success(resp, body);
        }
    }

    public async Task<byte[]> GetVaultObjectAsync(string relativeVaultKey, CancellationToken ct = default)
    {
        string objectKey = FullObjectKey(relativeVaultKey);
        using HttpRequestMessage req = CreateSignedRequest(HttpMethod.Get, objectKey, Array.Empty<(string, string)>(), Array.Empty<byte>());
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureS3Success(resp, err);
        }
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteVaultObjectAsync(string relativeVaultKey, CancellationToken ct = default)
    {
        string objectKey = FullObjectKey(relativeVaultKey);
        using HttpRequestMessage req = CreateSignedRequest(HttpMethod.Delete, objectKey, Array.Empty<(string, string)>(), Array.Empty<byte>());
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureS3Success(resp, err);
        }
    }

    // =========================================================================
    // AWS Signature Version 4 (AWS4-HMAC-SHA256)
    // =========================================================================

    internal HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        string objectKey,
        IReadOnlyList<(string Key, string Value)> queryParams,
        byte[] payload)
    {
        DateTime nowUtc = _utcClock();
        string amzDate = nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string dateStamp = nowUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        string payloadHash = payload.Length == 0
            ? EmptySha256Hex
            : Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        string bucket = _options.Bucket.Trim();
        string basePath = _endpointUri.AbsolutePath.Trim('/');

        string hostHeader;
        string canonicalPath;
        Uri requestUri;

        string cleanObjectKey = objectKey.TrimStart('/');
        if (_usePathStyle)
        {
            var segments = new List<string>();
            if (!string.IsNullOrEmpty(basePath)) segments.AddRange(basePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
            segments.Add(bucket);
            if (!string.IsNullOrEmpty(cleanObjectKey)) segments.AddRange(cleanObjectKey.Split('/', StringSplitOptions.RemoveEmptyEntries));

            canonicalPath = "/" + string.Join("/", segments.Select(AwsUriEncode));
            hostHeader = _endpointUri.IsDefaultPort ? _endpointUri.Host : $"{_endpointUri.Host}:{_endpointUri.Port}";
            requestUri = BuildUri(_endpointUri.Scheme, _endpointUri.Host, _endpointUri.Port, canonicalPath, queryParams);
        }
        else
        {
            string vhost = $"{bucket}.{_endpointUri.Host}";
            var segments = new List<string>();
            if (!string.IsNullOrEmpty(basePath)) segments.AddRange(basePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
            if (!string.IsNullOrEmpty(cleanObjectKey)) segments.AddRange(cleanObjectKey.Split('/', StringSplitOptions.RemoveEmptyEntries));

            canonicalPath = segments.Count == 0 ? "/" : "/" + string.Join("/", segments.Select(AwsUriEncode));
            hostHeader = _endpointUri.IsDefaultPort ? vhost : $"{vhost}:{_endpointUri.Port}";
            requestUri = BuildUri(_endpointUri.Scheme, vhost, _endpointUri.Port, canonicalPath, queryParams);
        }

        string canonicalQuery = BuildCanonicalQueryString(queryParams);
        string canonicalHeaders =
            $"host:{hostHeader.ToLowerInvariant()}\n" +
            $"x-amz-content-sha256:{payloadHash}\n" +
            $"x-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";

        string canonicalRequest =
            $"{method.Method}\n" +
            $"{canonicalPath}\n" +
            $"{canonicalQuery}\n" +
            $"{canonicalHeaders}\n" +
            $"{signedHeaders}\n" +
            $"{payloadHash}";

        string credentialScope = $"{dateStamp}/{_region}/s3/aws4_request";
        string canonicalRequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        string stringToSign =
            $"AWS4-HMAC-SHA256\n" +
            $"{amzDate}\n" +
            $"{credentialScope}\n" +
            $"{canonicalRequestHash}";

        byte[] signingKey = DeriveSigningKey(_options.SecretAccessKey.Trim(), dateStamp, _region, "s3");
        string signature = Convert.ToHexString(HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(stringToSign))).ToLowerInvariant();

        string authHeader =
            $"AWS4-HMAC-SHA256 Credential={_options.AccessKeyId.Trim()}/{credentialScope}, " +
            $"SignedHeaders={signedHeaders}, Signature={signature}";

        var req = new HttpRequestMessage(method, requestUri);
        req.Headers.Host = hostHeader;
        req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        req.Headers.TryAddWithoutValidation("Authorization", authHeader);

        if (payload.Length > 0 || method == HttpMethod.Put)
        {
            var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            req.Content = content;
        }

        return req;
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        byte[] kSecret = Encoding.UTF8.GetBytes("AWS4" + secretKey);
        byte[] kDate = HMACSHA256.HashData(kSecret, Encoding.UTF8.GetBytes(dateStamp));
        byte[] kRegion = HMACSHA256.HashData(kDate, Encoding.UTF8.GetBytes(region));
        byte[] kService = HMACSHA256.HashData(kRegion, Encoding.UTF8.GetBytes(service));
        return HMACSHA256.HashData(kService, Encoding.UTF8.GetBytes("aws4_request"));
    }

    internal static string AwsUriEncode(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(utf8.Length * 2);
        foreach (byte b in utf8)
        {
            if ((b >= 'A' && b <= 'Z') ||
                (b >= 'a' && b <= 'z') ||
                (b >= '0' && b <= '9') ||
                b == '-' || b == '_' || b == '.' || b == '~')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    private static string BuildCanonicalQueryString(IReadOnlyList<(string Key, string Value)> queryParams)
    {
        if (queryParams.Count == 0) return string.Empty;
        return string.Join("&", queryParams
            .Select(p => (EncodedKey: AwsUriEncode(p.Key), EncodedVal: AwsUriEncode(p.Value)))
            .OrderBy(p => p.EncodedKey, StringComparer.Ordinal)
            .ThenBy(p => p.EncodedVal, StringComparer.Ordinal)
            .Select(p => $"{p.EncodedKey}={p.EncodedVal}"));
    }

    private static Uri BuildUri(string scheme, string host, int port, string encodedPath, IReadOnlyList<(string Key, string Value)> query)
    {
        string portPart = (scheme == "http" && port == 80) || (scheme == "https" && port == 443) || port <= 0
            ? string.Empty
            : ":" + port.ToString(CultureInfo.InvariantCulture);
        string qs = BuildCanonicalQueryString(query);
        string raw = string.IsNullOrEmpty(qs)
            ? $"{scheme}://{host}{portPart}{encodedPath}"
            : $"{scheme}://{host}{portPart}{encodedPath}?{qs}";
        return new Uri(raw, UriKind.Absolute);
    }

    private string FullObjectKey(string relativeVaultKey)
    {
        string cleanRel = NormalizeKey(relativeVaultKey);
        return string.IsNullOrEmpty(_prefix) ? cleanRel : $"{_prefix}/{cleanRel}";
    }

    private static string NormalizeKey(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? string.Empty
            : key.Replace('\\', '/').Trim().Trim('/');

    private static bool IsManagedVaultRelativeKey(string relKey) =>
        relKey == "repo.json" ||
        (relKey.StartsWith("packs/", StringComparison.Ordinal) && relKey.EndsWith(".pack", StringComparison.Ordinal)) ||
        (relKey.StartsWith("index/", StringComparison.Ordinal) && relKey.EndsWith(".idx", StringComparison.Ordinal)) ||
        (relKey.StartsWith("snapshots/", StringComparison.Ordinal) && relKey.EndsWith(".snap", StringComparison.Ordinal));

    private static List<(string RelKey, string FullPath, long Length, int Priority)> EnumerateSyncableLocalFiles(string vaultPath)
    {
        var list = new List<(string, string, long, int)>();

        void AddDir(string subDir, string ext, int priority)
        {
            string dir = Path.Combine(vaultPath, subDir);
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir, "*" + ext, SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(vaultPath, file).Replace('\\', '/');
                list.Add((rel, file, new FileInfo(file).Length, priority));
            }
        }

        // Priority 0: packfiles, 1: pack indexes, 2: snapshots, 3: repo.json last.
        AddDir("packs", ".pack", priority: 0);
        AddDir("index", ".idx", priority: 1);
        AddDir("snapshots", ".snap", priority: 2);

        string repoHeader = Path.Combine(vaultPath, "repo.json");
        if (File.Exists(repoHeader))
            list.Add(("repo.json", repoHeader, new FileInfo(repoHeader).Length, 3));

        return list;
    }

    private static void WriteAtomicFile(string path, byte[] data)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = path + ".s3tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void EnsureS3Success(HttpResponseMessage resp, string body)
    {
        if (resp.IsSuccessStatusCode) return;

        string detail = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith('<'))
            {
                XDocument doc = XDocument.Parse(body);
                string? code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value;
                string? msg = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value;
                if (!string.IsNullOrEmpty(code) || !string.IsNullOrEmpty(msg))
                    detail = $"{code}: {msg}".Trim(' ', ':');
            }
        }
        catch { }

        if (string.IsNullOrEmpty(detail))
            detail = !string.IsNullOrWhiteSpace(body) ? (body.Length > 200 ? body[..200] + "…" : body.Trim()) : resp.ReasonPhrase ?? "S3 Error";

        throw new HttpRequestException($"S3 HTTP {(int)resp.StatusCode} ({detail})");
    }
}
