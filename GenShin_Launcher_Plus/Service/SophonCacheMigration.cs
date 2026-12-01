using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;

namespace GenShin_Launcher_Plus.Service;

internal static class SophonCacheMigration
{
    internal static async Task<int> RunAsync(string path, CancellationToken ct)
    {
        if (!GameInstallPathPolicy.TryNormalize(path, out var root, out var error))
            throw new IOException(error);

        var marker = ReadMarker(root);
        using var lease = await GameInstallCoordinator.Shared.AcquireAsync(new GameInstallIdentity(
            marker.GameBiz, root, marker.LocalVersion, marker.TargetVersion, GameDownloadMode.Patch,
            marker.Languages, Operation: GameInstallOperation.PreDownload), ct);
        marker = ReadMarker(root);
        if (marker.UsesSophonCacheIds)
        {
            var entries = marker.Entries.Where(entry => SophonPatchService.IsPatchCacheEntry(entry.RelativePath)).ToList();
            foreach (var entry in entries)
            {
                var patch = new PatchResource
                {
                    Id = entry.RelativePath[6..], Size = entry.Size, Length = entry.Size, MD5 = entry.MD5 ?? "",
                };
                if (!await SophonPatchService.PrepareCachedContainerAsync(root, patch, null, ct))
                    throw new IOException($"差分缓存缺失或校验失败：{entry.RelativePath}");
            }
            return entries.Count;
        }

        var branch = await HoYoPlayApiService.GetGameBranchAsync(marker.GameBiz, ct);
        var target = branch?.PreDownload?.Tag == marker.TargetVersion ? branch?.PreDownload : branch?.Main;
        if (target?.Tag != marker.TargetVersion || target.DiffTags?.Contains(marker.LocalVersion) != true)
            throw new IOException("官方接口未提供这批旧缓存对应的差分清单。");
        var config = await HoYoPlayApiService.GetGameConfigAsync(marker.GameBiz, ct);
        var selection = await SophonResourceSelection.ReadAsync(target, root, config, ct);
        var languages = marker.Languages.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = await SophonPatchService.PlanPredownloadAsync(marker.GameBiz, root, target, marker.LocalVersion,
            selection, languages, [], Console.WriteLine, ct);
        if (plan.Items.Any(item => !item.IsCached))
            throw new IOException("部分旧差分缓存缺失或校验失败。请通过启动器预下载缺少的文件。");

        marker.Entries = plan.GetCacheEntries(root).ToList();
        marker.UsesSophonCacheIds = true;
        ct.ThrowIfCancellationRequested();
        PredownloadMarkerService.Commit(marker);
        return plan.Items.Count;
    }

    private static PredownloadMarker ReadMarker(string root)
    {
        var marker = PredownloadMarkerService.TryRead(root);
        if (marker is not { Schema: 1, Mode: GameDownloadMode.Patch, Entries.Count: > 0, Languages: not null } ||
            !HoYoPlayGameMap.IsKnown(marker.GameBiz) ||
            !string.Equals(marker.InstallPath, GameInstallCoordinator.NormalizePath(root), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(marker.LocalVersion, GameStateService.GetLocalVersion(root)?.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !Version.TryParse(marker.TargetVersion, out _))
            throw new IOException("安装目录下没有与本机版本匹配的差分预下载记录。");
        return marker;
    }
}
