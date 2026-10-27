using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using ZstdSharp;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>Where release blobs come from. Fixtures use a directory, production uses HTTP.</summary>
public interface IUpdateBlobSource
{
    Task<bool> FetchAsync(
        string url,
        string destinationPath,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class HttpBlobSource : IUpdateBlobSource
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(30) };

    public async Task<bool> FetchAsync(
        string url,
        string destinationPath,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await Client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;

        long total = response.Content.Headers.ContentLength ?? 0;
        long done = 0;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        await using (var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                done += read;
                progress?.Invoke(done, total);
            }
        }
        return true;
    }
}

/// <summary>Local blob store keyed by file name, used offline and by the fixtures.</summary>
public sealed class DirectoryBlobSource : IUpdateBlobSource
{
    private readonly string _root;

    public DirectoryBlobSource(string root) => _root = Path.GetFullPath(root);

    public Task<bool> FetchAsync(
        string url,
        string destinationPath,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string name = Path.GetFileName((url ?? "").Split('?')[0]);
        string source = Path.Combine(_root, name);
        if (!File.Exists(source)) return Task.FromResult(false);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        File.Copy(source, destinationPath, true);
        long size = new FileInfo(destinationPath).Length;
        progress?.Invoke(size, size);
        return Task.FromResult(true);
    }
}

/// <summary>
/// Produces a fully verified staging copy of the new version. Nothing in the
/// installation is touched here: a failure only discards the staging directory, so
/// the running version stays intact and startable.
/// </summary>
public sealed class UpdateStagingService
{
    private readonly IUpdateBlobSource _source;
    private readonly string _cacheRoot;

    public UpdateStagingService(IUpdateBlobSource source, string cacheRoot)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _cacheRoot = Path.GetFullPath(cacheRoot);
    }

    /// <summary>Reports (bytesDone, bytesTotal) while blobs are fetched.</summary>
    public Action<long, long>? ProgressChanged { get; set; }

    public string BlobCacheRoot => Path.Combine(_cacheRoot, "blobs");

    public async Task<UpdateStageResult> StageAsync(
        UpdatePlan plan,
        string stagingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!plan.CanApply)
            return new UpdateStageResult(false, UpdatePhase.Failed, plan.Message);

        try
        {
            if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, true);
            Directory.CreateDirectory(stagingDirectory);
            Directory.CreateDirectory(BlobCacheRoot);

            long total = plan.DownloadBytes;
            long done = 0;
            var staged = new List<string>();

            // Files whose content already exists in the installation are copied
            // locally; the hash is verified after the copy either way.
            foreach (var file in plan.Reuse)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? target = UpdatePaths.Combine(stagingDirectory, file.RelativePath);
                if (target is null || file.LocalSourcePath is null)
                    return await FailAsync(stagingDirectory, $"暂存路径不安全：{file.RelativePath}。").ConfigureAwait(false);

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file.LocalSourcePath, target, true);
                var (ok, _) = await UpdateHashes.VerifyFileAsync(target, file.Size, file.Hash, cancellationToken)
                    .ConfigureAwait(false);
                if (!ok)
                    return await FailAsync(stagingDirectory, $"本地复用文件校验失败：{file.RelativePath}。").ConfigureAwait(false);
                staged.Add(file.RelativePath);
            }

            foreach (var file in plan.Download)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? target = UpdatePaths.Combine(stagingDirectory, file.RelativePath);
                if (target is null)
                    return await FailAsync(stagingDirectory, $"暂存路径不安全：{file.RelativePath}。").ConfigureAwait(false);

                string blobPath = Path.Combine(BlobCacheRoot, file.Id);
                if (!await IsBlobUsableAsync(blobPath, file, cancellationToken).ConfigureAwait(false))
                {
                    if (File.Exists(blobPath)) File.Delete(blobPath);
                    bool fetched = await _source.FetchAsync(file.Url, blobPath, null, cancellationToken).ConfigureAwait(false);
                    if (!fetched)
                        return await FailAsync(stagingDirectory, $"无法下载更新文件：{file.RelativePath}。").ConfigureAwait(false);
                    if (!await IsBlobUsableAsync(blobPath, file, cancellationToken).ConfigureAwait(false))
                        return await FailAsync(stagingDirectory, $"下载内容校验失败：{file.RelativePath}。").ConfigureAwait(false);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (file.Compressed)
                {
                    await using var input = File.OpenRead(blobPath);
                    await using var zstd = new DecompressionStream(input);
                    await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                    await zstd.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    File.Copy(blobPath, target, true);
                }

                var (ok, _) = await UpdateHashes.VerifyFileAsync(target, file.Size, file.Hash, cancellationToken)
                    .ConfigureAwait(false);
                if (!ok)
                    return await FailAsync(stagingDirectory, $"暂存文件校验失败：{file.RelativePath}。").ConfigureAwait(false);

                staged.Add(file.RelativePath);
                done += file.Size;
                ProgressChanged?.Invoke(done, total);
            }

            string message = $"已暂存 {staged.Count} 个文件（下载 {plan.Download.Count} 个，复用 {plan.Reuse.Count} 个）。";
            Logger.Info($"Update staged: {message}", "Update");
            return new UpdateStageResult(true, UpdatePhase.Ready, message, stagingDirectory, staged);
        }
        catch (OperationCanceledException)
        {
            TryDelete(stagingDirectory);
            return new UpdateStageResult(false, UpdatePhase.Failed, "更新已取消，原版本未改动。");
        }
        catch (Exception ex)
        {
            Logger.Error($"Update staging failed: {ex.GetType().Name}: {ex.Message}", "Update");
            TryDelete(stagingDirectory);
            return new UpdateStageResult(false, UpdatePhase.Failed, $"准备更新失败：{ex.Message}");
        }
    }

    /// <summary>
    /// A cached blob is reused when it is complete. For a compressed blob that means
    /// the declared compressed size and hash; the decompressed result is verified
    /// against the file hash afterwards in every case.
    /// </summary>
    private static async Task<bool> IsBlobUsableAsync(string blobPath, UpdateFilePlan file, CancellationToken cancellationToken)
    {
        if (!File.Exists(blobPath)) return false;
        long length = new FileInfo(blobPath).Length;
        if (length <= 0) return false;
        if (!file.Compressed) return true;
        if (file.CompressedSize > 0 && length != file.CompressedSize) return false;
        if (string.IsNullOrWhiteSpace(file.CompressedHash)) return true;
        var (ok, _) = await UpdateHashes.VerifyFileAsync(blobPath, 0, file.CompressedHash!, cancellationToken)
            .ConfigureAwait(false);
        return ok;
    }

    private static Task<UpdateStageResult> FailAsync(string stagingDirectory, string message)
    {
        TryDelete(stagingDirectory);
        return Task.FromResult(new UpdateStageResult(false, UpdatePhase.Failed, message));
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (Exception ex) { Logger.Debug($"Staging cleanup skipped: {ex.GetType().Name}", "Update"); }
    }
}
