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
