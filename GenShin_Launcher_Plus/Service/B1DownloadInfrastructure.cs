using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Download modes exposed by the HoYoPlay launcher protocol.  Patch is a
/// delta-first mode; it must always have a chunk or package fallback.
/// </summary>
public enum GameDownloadMode
{
    Auto = 0,
    Chunk = 1,
    Patch = 2,
    CompressedPackage = 3,
    SingleFile = 4,
}

public sealed record DownloadModeDecision(
    GameDownloadMode Mode,
    GameDownloadMode? Fallback,
    string Reason,
    bool IsFallback);

/// <summary>Converts official API values and user preferences into one safe mode.</summary>
public static class GameDownloadModeResolver
{
    public static GameDownloadMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return GameDownloadMode.Auto;
        return value.Trim().ToUpperInvariant() switch
        {
            "DOWNLOAD_MODE_CHUNK" or "CHUNK" => GameDownloadMode.Chunk,
            "DOWNLOAD_MODE_LDIFF" or "LDIFF" or "PATCH" => GameDownloadMode.Patch,
            "DOWNLOAD_MODE_FILE" or "FILE" or "SINGLE_FILE" => GameDownloadMode.SingleFile,
            "DOWNLOAD_MODE_PACKAGE" or "PACKAGE" or "COMPRESSED_PACKAGE" => GameDownloadMode.CompressedPackage,
            _ => GameDownloadMode.Auto,
        };
    }

    public static DownloadModeDecision Resolve(
        GameDownloadMode preference,
        string? officialDefault,
        bool hasChunk,
        bool hasPatch,
        bool hasPackage,
        bool hasSingleFile)
    {
        var requested = preference == GameDownloadMode.Auto ? Parse(officialDefault) : preference;
        var available = new HashSet<GameDownloadMode>();
        if (hasChunk) available.Add(GameDownloadMode.Chunk);
        if (hasPatch) available.Add(GameDownloadMode.Patch);
        if (hasPackage) available.Add(GameDownloadMode.CompressedPackage);
        if (hasSingleFile) available.Add(GameDownloadMode.SingleFile);

        if (requested == GameDownloadMode.Patch && !hasPatch)
        {
            var fallback = hasChunk
                ? GameDownloadMode.Chunk
                : hasPackage
                    ? GameDownloadMode.CompressedPackage
                    : hasSingleFile
                        ? GameDownloadMode.SingleFile
                        : GameDownloadMode.Auto;
            return new(fallback, null, "差分资源不可用，已回退到可用的完整资源模式。", true);
        }
        if (requested != GameDownloadMode.Auto && available.Contains(requested))
            return new(requested, requested == GameDownloadMode.Patch && hasChunk ? GameDownloadMode.Chunk : null, "已按下载偏好选择资源模式。", false);

        var selected = available.Contains(requested)
            ? requested
            : available.Contains(GameDownloadMode.Chunk)
                ? GameDownloadMode.Chunk
                : available.Contains(GameDownloadMode.CompressedPackage)
                    ? GameDownloadMode.CompressedPackage
                    : available.Contains(GameDownloadMode.SingleFile)
                        ? GameDownloadMode.SingleFile
                        : GameDownloadMode.Auto;
        var reason = selected == GameDownloadMode.Auto
            ? "服务器没有返回可用的资源计划。"
            : requested == selected
                ? "已使用服务器默认下载模式。"
                : "服务器默认模式不可用，已选择可用回退。";
        return new(selected, selected == GameDownloadMode.Patch && hasChunk ? GameDownloadMode.Chunk : null, reason, requested != selected);
    }
}

/// <summary>
/// A small process-wide token bucket.  Setting zero disables throttling and
/// changing the value affects the next read in every install task.
/// </summary>
public sealed class DownloadRateLimiter
{
    private readonly object _gate = new();
    private long _bytesPerSecond;
    private DateTimeOffset _nextAvailable = DateTimeOffset.UtcNow;

    public long BytesPerSecond
    {
        get { lock (_gate) return _bytesPerSecond; }
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = Math.Max(0, value);
                if (_bytesPerSecond == 0) _nextAvailable = DateTimeOffset.UtcNow;
            }
        }
    }

    public async ValueTask WaitAsync(long bytes, CancellationToken ct = default)
    {
        if (bytes <= 0) return;
        TimeSpan delay;
        lock (_gate)
        {
            if (_bytesPerSecond <= 0) return;
            var now = DateTimeOffset.UtcNow;
            var start = _nextAvailable > now ? _nextAvailable : now;
            _nextAvailable = start + TimeSpan.FromSeconds((double)bytes / _bytesPerSecond);
            delay = start - now;
        }
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}

public static class DownloadLimiter
{
    public static DownloadRateLimiter Shared { get; } = new();
}

public static class FileHashing
{
    public static bool IsMd5(string? value) => value?.Length == 32 && value.All(Uri.IsHexDigit);

    public static async Task<bool> MatchesAsync(string path, long expectedLength, string? expectedMd5,
        CancellationToken ct = default)
    {
        if (!File.Exists(path) || expectedLength < 0) return false;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != expectedLength) return false;
            if (!IsMd5(expectedMd5)) return true;
            var hash = await Runtime.ResourceWork.HashAsync(stream, HashAlgorithmName.MD5, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash).Equals(expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool Matches(string path, long expectedLength, string? expectedMd5)
        => MatchesAsync(path, expectedLength, expectedMd5).GetAwaiter().GetResult();
}

public sealed class DownloadPartException : IOException
{
    public DownloadPartException(string message) : base(message) { }
}

/// <summary>
/// HTTP downloader shared by package, WPF, SDK and single-file paths.
/// It keeps a validated .part file on interruption and handles servers that
/// ignore Range, reject it with 416, or replace an object behind the URL.
/// </summary>
public static class ResumableDownloadService
{
    private const int BufferSize = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task DownloadAsync(
        HttpClient client,
        string url,
        string destination,
        long expectedLength,
        string? expectedMd5,
        CancellationToken ct = default,
        Action<long>? progress = null,
        DownloadRateLimiter? limiter = null,
        int maxRetries = 5,
        Action<long>? reusedProgress = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only HTTP(S) download URLs are supported.", nameof(url));
        if (expectedLength < 0) throw new ArgumentOutOfRangeException(nameof(expectedLength));

        long reportedPosition = 0;
        void ReportPosition(long position, bool fromNetwork)
        {
            var change = position - reportedPosition;
            reportedPosition = position;
            if (change != 0)
                (fromNetwork ? progress : reusedProgress ?? progress)?.Invoke(change);
        }

        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
        if (await FileHashing.MatchesAsync(destination, expectedLength, expectedMd5, ct).ConfigureAwait(false))
        {
            ReportPosition(expectedLength, fromNetwork: false);
            return;
        }

        var part = destination + ".part";
        var metadataPath = part + ".json";
        var metadata = ReadMetadata(metadataPath);
        if (metadata is null || !string.Equals(metadata.Url, url, StringComparison.Ordinal) ||
            metadata.ExpectedLength != expectedLength)
        {
            DeletePartial(part, metadataPath);
            metadata = new DownloadPartMetadata { Url = url, ExpectedLength = expectedLength };
        }

        limiter ??= DownloadLimiter.Shared;
        Exception? last = null;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var currentLength = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (currentLength > expectedLength)
                {
                    DeletePartial(part, metadataPath);
                    currentLength = 0;
                }
                if (currentLength == expectedLength &&
                    await FileHashing.MatchesAsync(part, expectedLength, expectedMd5, ct).ConfigureAwait(false))
                {
                    Promote(part, destination, metadataPath);
                    ReportPosition(expectedLength, fromNetwork: false);
                    return;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (currentLength > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(currentLength, null);
                    if (!string.IsNullOrWhiteSpace(metadata.ETag))
                        request.Headers.TryAddWithoutValidation("If-Range", metadata.ETag);
                    else if (DateTimeOffset.TryParse(metadata.LastModified, out var lastModified))
                        request.Headers.IfRange = new RangeConditionHeaderValue(lastModified);
                }
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    if (currentLength == expectedLength &&
                        await FileHashing.MatchesAsync(part, expectedLength, expectedMd5, ct).ConfigureAwait(false))
                    {
                        Promote(part, destination, metadataPath);
                        ReportPosition(expectedLength, fromNetwork: false);
                        return;
                    }
                    DeletePartial(part, metadataPath);
                    metadata = new DownloadPartMetadata { Url = url, ExpectedLength = expectedLength };
                    continue;
                }

                if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or (HttpStatusCode)429)
                    throw new HttpRequestException($"Remote server returned {(int)response.StatusCode}.");
                response.EnsureSuccessStatusCode();

                var isPartial = response.StatusCode == HttpStatusCode.PartialContent;
                if (currentLength > 0 && !isPartial)
                {
                    // A 200 to a ranged request is a valid server response but
                    // means the server ignored Range.  Restart from byte zero.
                    DeletePartial(part, metadataPath);
                    currentLength = 0;
                }
                if (isPartial)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From != currentLength || range.To is null || range.To < range.From)
                    {
                        DeletePartial(part, metadataPath);
                        throw new DownloadPartException("服务器返回了不匹配的 Content-Range。");
                    }
                    if (range.Length.HasValue && range.Length.Value != expectedLength)
                    {
                        DeletePartial(part, metadataPath);
                        throw new DownloadPartException("远端资源长度已变化。");
                    }
                }

                var responseEtag = response.Headers.ETag?.Tag;
                if (!string.IsNullOrWhiteSpace(metadata.ETag) && !string.IsNullOrWhiteSpace(responseEtag) &&
                    !string.Equals(metadata.ETag, responseEtag, StringComparison.Ordinal))
                {
                    DeletePartial(part, metadataPath);
                    metadata = new DownloadPartMetadata { Url = url, ExpectedLength = expectedLength };
                    continue;
                }
                var responseLastModified = response.Content.Headers.LastModified?.ToString();
                if (!string.IsNullOrWhiteSpace(metadata.LastModified) &&
                    !string.IsNullOrWhiteSpace(responseLastModified) &&
                    !string.Equals(metadata.LastModified, responseLastModified, StringComparison.Ordinal))
                {
                    DeletePartial(part, metadataPath);
                    metadata = new DownloadPartMetadata { Url = url, ExpectedLength = expectedLength };
                    continue;
                }
                metadata.ETag ??= responseEtag;
                metadata.LastModified ??= responseLastModified;
                // Persist the validator before reading the body so an
                // interrupted transfer cannot later append bytes from a new
                // object served at the same URL.
                WriteMetadata(metadataPath, metadata);
                ReportPosition(currentLength, fromNetwork: false);

                await using (var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    output.Position = currentLength;
                    await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buffer = new byte[BufferSize];
                    while (true)
                    {
                        await Runtime.ResourceWork.WaitAsync(ct).ConfigureAwait(false);
                        int read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                        if (read == 0) break;
                        if (output.Position > expectedLength - read)
                            throw new DownloadPartException("下载内容超过清单长度。");
                        await limiter.WaitAsync(read, ct).ConfigureAwait(false);
                        await Runtime.ResourceWork.WaitAsync(ct).ConfigureAwait(false);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        ReportPosition(output.Position, fromNetwork: true);
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                    output.Flush(true);
                }

                var actualLength = new FileInfo(part).Length;
                if (actualLength != expectedLength)
                    throw new DownloadPartException($"下载长度不匹配：expected={expectedLength}, actual={actualLength}。");
                if (!await FileHashing.MatchesAsync(part, expectedLength, expectedMd5, ct).ConfigureAwait(false))
                {
                    DeletePartial(part, metadataPath);
                    throw new DownloadPartException("下载文件校验失败，已丢弃残片。");
                }

                WriteMetadata(metadataPath, metadata);
                Promote(part, destination, metadataPath);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (attempt < maxRetries)
            {
                last = ex;
                var delay = TimeSpan.FromMilliseconds(Math.Min(16000, 500 * Math.Pow(2, attempt)));
                Logger.Debug($"Resumable download retry {attempt + 1}: {url} ({ex.Message})", "Download");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                last = ex;
                break;
            }
        }
        throw new IOException($"下载失败：{Path.GetFileName(destination)}。", last);
    }

    private static DownloadPartMetadata? ReadMetadata(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<DownloadPartMetadata>(File.ReadAllText(path), JsonOptions)
                : null;
        }
        catch { return null; }
    }

    private static void WriteMetadata(string path, DownloadPartMetadata metadata)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(metadata, JsonOptions));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void Promote(string part, string destination, string metadataPath)
    {
        if (!File.Exists(part)) throw new FileNotFoundException("下载残片不存在。", part);
        File.Move(part, destination, true);
        if (File.Exists(metadataPath)) File.Delete(metadataPath);
    }

    private static void DeletePartial(string part, string metadataPath)
    {
        try { if (File.Exists(part)) File.Delete(part); } catch { }
        try { if (File.Exists(metadataPath)) File.Delete(metadataPath); } catch { }
    }

    private sealed class DownloadPartMetadata
    {
        public string Url { get; set; } = "";
        public long ExpectedLength { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
    }
}

public sealed record InstallSpaceEstimate(
    long DownloadBytes,
    long UncompressedBytes,
    long PatchBytes,
    long CacheBytes,
    long ReservedBytes,
    long RequiredBytes,
    long AvailableBytes,
    bool IsEnough,
    string? FailureReason);

public static class InstallSpaceService
{
    public static InstallSpaceEstimate EstimateChunkRemainder(ChunkDownloadPlan plan)
    {
        var pending = plan.Files.Where(x => !x.IsFinished).ToList();
        return Estimate(plan.InstallPath, pending.Sum(x => x.Chunks.Sum(c => c.CompressedSize)), pending.Sum(x => x.Size));
    }
    public static InstallSpaceEstimate Estimate(
        string installPath,
        long downloadBytes,
        long uncompressedBytes,
        long patchBytes = 0,
        long cacheBytes = 0,
        bool predownloadOnly = false,
        long reservedBytes = 64L * 1024 * 1024)
    {
        var available = GetAvailableBytes(installPath);
        downloadBytes = Math.Max(0, downloadBytes);
        uncompressedBytes = Math.Max(0, uncompressedBytes);
        patchBytes = Math.Max(0, patchBytes);
        cacheBytes = Math.Max(0, cacheBytes);
        reservedBytes = Math.Max(0, reservedBytes);

        // A predownload owns only its cache.  Installation needs the new
        // output plus the largest temporary input (package or patch).
        var required = predownloadOnly
            ? checked(cacheBytes + patchBytes + reservedBytes)
            : checked(uncompressedBytes + Math.Max(downloadBytes, patchBytes) + cacheBytes + reservedBytes);
        var enough = available < 0 || available >= required;
        return new(downloadBytes, uncompressedBytes, patchBytes, cacheBytes, reservedBytes,
            required, available, enough, enough ? null : $"磁盘空间不足，需要 {FormatBytes(required)}，可用 {FormatBytes(available)}。");
    }

    public static void EnsureEnough(InstallSpaceEstimate estimate)
    {
        if (!estimate.IsEnough) throw new IOException(estimate.FailureReason ?? "磁盘空间不足。");
    }

    public static long GetAvailableBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    public static string FormatBytes(long value)
    {
        const double kb = 1024, mb = 1024 * 1024, gb = 1024 * 1024 * 1024;
        if (value >= gb) return $"{value / gb:F2} GB";
        if (value >= mb) return $"{value / mb:F1} MB";
        if (value >= kb) return $"{value / kb:F1} KB";
        return $"{value} B";
    }
}

public static class GameInstallPathPolicy
{
    public static bool TryNormalize(string path, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(path)) { error = "安装目录不能为空。"; return false; }
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrWhiteSpace(root)) { error = "安装目录没有有效磁盘根。"; return false; }
            if (string.Equals(normalized, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            { error = "不能将磁盘根目录作为游戏安装目录。"; return false; }
            if (File.Exists(normalized)) { error = "安装目录已被同名文件占用。"; return false; }
            return true;
        }
        catch (Exception ex) { error = $"安装目录无效：{ex.Message}"; return false; }
    }

    public static bool Validate(string path, IEnumerable<string?> otherPaths, out string? error)
    {
        if (!TryNormalize(path, out var normalized, out error)) return false;
        foreach (var other in otherPaths.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            if (!TryNormalize(other!, out var otherNormalized, out _)) continue;
            if (SameOrNested(normalized, otherNormalized))
            {
                error = "安装目录与其他区服目录重叠。请使用独立目录，资源复用会通过硬链接完成。";
                return false;
            }
        }
        return true;
    }

    public static bool SameOrNested(string left, string right)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ResourceBlacklistOptions
{
    public bool Enabled { get; init; }
    public string? FilePath { get; init; }
}

public sealed record ResourceBlacklistReadResult(IReadOnlyList<string> Patterns, string? Error);

public static class ResourceBlacklistService
{
    public static IReadOnlyList<string> ReadPatterns(ResourceBlacklistOptions options)
        => Read(options).Patterns;

    public static ResourceBlacklistReadResult Read(ResourceBlacklistOptions options)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.FilePath) || !File.Exists(options.FilePath))
            return new(Array.Empty<string>(), null);
        try
        {
            var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalid = 0;
            foreach (var line in File.ReadLines(options.FilePath))
            {
                var raw = line.Trim();
                if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith(';')) continue;
                if (raw.StartsWith('{'))
                {
                    try
                    {
                        using var json = JsonDocument.Parse(raw);
                        if (json.RootElement.TryGetProperty("fileName", out var fileName) &&
                            fileName.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(fileName.GetString()))
                        {
                            patterns.Add(fileName.GetString()!);
                        }
                        else invalid++;
                    }
                    catch (JsonException) { invalid++; }
                }
                else
                {
                    // Launcher-local files may intentionally contain plain
                    // glob patterns; keep that format separate from the
                    // official JSON-lines blacklist above.
                    patterns.Add(raw);
                }
            }
            var error = invalid == 0 ? null : $"资源黑名单中有 {invalid} 行无法解析，已忽略。";
            if (error != null) Logger.Warn(error, "Install");
            return new(patterns.ToList(), error);
        }
        catch (Exception ex)
        {
            var error = $"无法读取资源黑名单：{ex.Message}";
            Logger.Warn(error, "Install");
            return new(Array.Empty<string>(), error);
        }
    }

    public static bool IsBlacklisted(string relativePath, IReadOnlyList<string> patterns)
    {
        var path = relativePath.Replace('\\', '/');
        foreach (var raw in patterns)
        {
            var pattern = raw.Replace('\\', '/');
            if (pattern.Length == 0) continue;
            var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            if (Regex.IsMatch(path, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
        }
        return false;
    }

    public static int Apply(ChunkDownloadPlan plan, ResourceBlacklistOptions options)
    {
        var patterns = ReadPatterns(options);
        if (patterns.Count == 0) return 0;
        var before = plan.Files.Count;
        plan.Files = plan.Files.Where(x => !IsBlacklisted(x.RelativePath, patterns)).ToList();
        plan.TotalFiles = plan.Files.Count;
        plan.TotalChunks = plan.Files.Sum(x => x.Chunks.Count);
        plan.TotalBytes = plan.Files.Sum(x => x.Chunks.Sum(c => c.CompressedSize));
        plan.TotalUncompressedBytes = plan.Files.Sum(x => x.Size);
        return before - plan.Files.Count;
    }
}

public sealed class PredownloadMarker
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("game_biz")] public string GameBiz { get; set; } = "";
    [JsonPropertyName("install_path")] public string InstallPath { get; set; } = "";
    [JsonPropertyName("local_version")] public string LocalVersion { get; set; } = "";
    [JsonPropertyName("target_version")] public string TargetVersion { get; set; } = "";
    [JsonPropertyName("mode")] public GameDownloadMode Mode { get; set; }
    [JsonPropertyName("sophon_cache_ids")] public bool UsesSophonCacheIds { get; set; }
    [JsonPropertyName("languages")] public List<string> Languages { get; set; } = new();
    [JsonPropertyName("entries")] public List<PredownloadCacheEntry> Entries { get; set; } = new();
    [JsonPropertyName("committed_at")] public DateTimeOffset CommittedAt { get; set; }
}

public sealed class PredownloadCacheEntry
{
    [JsonPropertyName("relative_path")] public string RelativePath { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("md5")] public string? MD5 { get; set; }
}

/// <summary>Versioned, atomic predownload state; legacy config text is only a compatibility projection.</summary>
public static class PredownloadMarkerService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string GetMarkerPath(string installPath) => Path.Combine(installPath, ".glp-predownload.json");

    internal static bool NeedsSophonCacheMigration(PredownloadMarker marker)
        => marker.Mode == GameDownloadMode.Patch && !marker.UsesSophonCacheIds &&
            marker.Entries.Any(entry => CrossServerReuseService.IsMd5(entry.MD5) &&
                string.Equals(entry.RelativePath.Replace('\\', '/'), "ldiff/" + entry.MD5,
                    StringComparison.OrdinalIgnoreCase));

    public static async Task<bool> IsCompleteAsync(string installPath, string gameBiz, string? localVersion,
        string targetVersion, IEnumerable<string>? languages = null, CancellationToken ct = default)
    {
        var marker = TryRead(installPath);
        if (marker == null || marker.Schema != 1 ||
            !string.Equals(marker.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(GameInstallCoordinator.NormalizePath(marker.InstallPath),
                GameInstallCoordinator.NormalizePath(installPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(marker.TargetVersion, targetVersion, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(localVersion) && !string.Equals(marker.LocalVersion, localVersion, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (languages != null)
        {
            var expectedLanguages = NormalizeLanguages(languages);
            if (!marker.Languages.SequenceEqual(expectedLanguages, StringComparer.OrdinalIgnoreCase)) return false;
        }
        if (!File.Exists(Path.Combine(installPath, "config.ini"))) return false;
        foreach (var entry in marker.Entries)
        {
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RelativePath);
            if (path == null || !await FileHashing.MatchesAsync(path, entry.Size, entry.MD5, ct).ConfigureAwait(false)) return false;
        }
        return marker.Entries.Count > 0;
    }

    public static PredownloadMarker? TryRead(string installPath)
    {
        try
        {
            var path = GetMarkerPath(installPath);
            return File.Exists(path) ? JsonSerializer.Deserialize<PredownloadMarker>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch { return null; }
    }

    public static void Commit(PredownloadMarker marker)
    {
        if (string.IsNullOrWhiteSpace(marker.GameBiz) || string.IsNullOrWhiteSpace(marker.InstallPath) ||
            string.IsNullOrWhiteSpace(marker.TargetVersion) || marker.Entries.Count == 0)
            throw new InvalidDataException("预下载标记缺少任务身份或缓存清单。");

        var markerPath = GetMarkerPath(marker.InstallPath);
        Directory.CreateDirectory(marker.InstallPath);
        marker.CommittedAt = DateTimeOffset.UtcNow;
        WriteAtomic(markerPath, JsonSerializer.Serialize(marker, JsonOptions));
        try
        {
            var configPath = Path.Combine(marker.InstallPath, "config.ini");
            var text = File.Exists(configPath) ? File.ReadAllText(configPath) : "[General]\r\n";
            text = Regex.Replace(text, @"(?im)^\s*predownload\s*=.*(?:\r?\n|$)", "");
            var audio = string.Join('|', NormalizeLanguages(marker.Languages));
            text = text.TrimEnd() + $"\r\npredownload={marker.LocalVersion},{marker.TargetVersion},{audio}\r\n";
            WriteAtomic(configPath, text);
        }
        catch
        {
            try { if (File.Exists(markerPath)) File.Delete(markerPath); } catch { }
            throw;
        }
    }

    public static void Clear(string installPath)
    {
        var marker = GetMarkerPath(installPath);
        if (File.Exists(marker)) File.Delete(marker);
        var config = Path.Combine(installPath, "config.ini");
        if (!File.Exists(config)) return;
        var text = Regex.Replace(File.ReadAllText(config), @"(?im)^\s*predownload\s*=.*(?:\r?\n|$)", "");
        WriteAtomic(config, text);
    }

    private static List<string> NormalizeLanguages(IEnumerable<string>? values)
        => (values ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static void WriteAtomic(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
