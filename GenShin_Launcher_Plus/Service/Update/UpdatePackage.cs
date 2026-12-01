using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service.Update;

public sealed record PackageExtractionResult(
    bool Success,
    string Message,
    IReadOnlyList<UpdatePlanFileEntry> Files,
    string StagingDirectory)
{
    public static PackageExtractionResult Failure(string message, string stagingDirectory)
        => new(false, message, Array.Empty<UpdatePlanFileEntry>(), stagingDirectory);
}

/// <summary>
/// Unpacks a published update package into a staging directory. Every entry is
/// validated before it is written, and entries that belong to user state are
/// skipped, so a package can never place files outside the staging area or
/// overwrite settings and user data.
/// </summary>
public static class UpdatePackage
{
    public const string PackageFileName = "package.zip";

    public static async Task<PackageExtractionResult> ExtractAsync(
        string packagePath,
        string stagingDirectory,
        string userDataRoot,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(packagePath))
            return PackageExtractionResult.Failure("更新包不存在。", stagingDirectory);

        try
        {
            if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, true);
            Directory.CreateDirectory(stagingDirectory);

            var files = new List<UpdatePlanFileEntry>();
            int skipped = 0;
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    string relative = entry.FullName.Replace('/', '\\');
                    if (!UpdatePaths.IsSafeRelativePath(relative))
                        return Fail(stagingDirectory, $"更新包包含不安全路径：{entry.FullName}，已取消。");
                    if (UpdatePaths.IsProtectedRelativePath(relative, userDataRoot))
                    {
                        skipped++;
                        continue;
                    }

                    string? target = UpdatePaths.Combine(stagingDirectory, relative);
                    if (target is null)
                        return Fail(stagingDirectory, $"更新包包含不安全路径：{entry.FullName}，已取消。");

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var source = entry.Open())
                    await using (var output = File.Create(target))
                        await Runtime.ResourceWork.CopyAsync(source, output, cancellationToken).ConfigureAwait(false);
                    string hash = await UpdateHashes.ComputeFileAsync(target, cancellationToken).ConfigureAwait(false);
                    files.Add(new UpdatePlanFileEntry
                    {
                        Path = relative,
                        Size = new FileInfo(target).Length,
                        Hash = hash,
                    });
                }
            }

            if (files.Count == 0)
                return Fail(stagingDirectory, "更新包中没有任何可用文件。");

            string message = $"更新包已解压并校验 {files.Count} 个文件"
                             + (skipped > 0 ? $"，跳过 {skipped} 个受保护路径（不覆盖配置与用户数据）" : "")
                             + "。";
            return new PackageExtractionResult(true, message, files, stagingDirectory);
        }
        catch (OperationCanceledException)
        {
            TryDelete(stagingDirectory);
            return PackageExtractionResult.Failure("更新已取消，原版本未改动。", stagingDirectory);
        }
        catch (Exception ex)
        {
            TryDelete(stagingDirectory);
            return PackageExtractionResult.Failure($"解压更新包失败：{ex.Message}", stagingDirectory);
        }
    }

    private static PackageExtractionResult Fail(string stagingDirectory, string message)
    {
        TryDelete(stagingDirectory);
        return PackageExtractionResult.Failure(message, stagingDirectory);
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch { }
    }
}
