using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using ZstdSharp;

namespace GenShin_Launcher_Plus.Service;

public partial class GameInstallService
{
    // 跨服资源发现、版本配置和安装缓存清理。
    private static Task<bool> TryLinkDownloadAsync(string targetRoot, string target, string sourceRoot, string source,
        long size, string md5, CancellationToken ct)
        => CrossServerReuseService.LinkVerifiedAsync(targetRoot, new ChunkDownloadFile
        {
            RelativePath = Path.GetRelativePath(targetRoot, target),
            FullPath = target,
            Size = size,
            MD5 = md5,
        }, sourceRoot, source, ct);

    private static HashSet<string> GetInstalledAudioManifestFields(string gameBiz, string installPath, GameLaunchConfig? config)
    {
        var biz = new GameBiz(HoYoPlayGameMap.ToAppBiz(gameBiz));
        return GetAudioPackStatus(installPath, GameProfiles.FindById(biz.Game), biz, config)
            .Where(pack => pack.IsInstalled).Select(pack => pack.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private HashSet<string> GetAudioManifestFields(string gameBiz, string? installPath)
    {
        var selected = _session.Data.GetSelectedAudioLanguages(gameBiz);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in selected)
        {
            var field = VoicePackageRecords.NormalizeField(language);
            if (!string.IsNullOrWhiteSpace(field)) fields.Add(field);
        }

        // Existing installs remain compatible with the old behavior: when no
        // explicit selection exists, keep the languages already present.
        if (fields.Count == 0 && !_session.Data.HasSelectedAudioLanguages(gameBiz) && !string.IsNullOrEmpty(installPath))
            fields.UnionWith(GetInstalledAudioManifestFields(gameBiz, installPath, _activeGameConfig));
        return fields;
    }

    /// <summary>
    /// 按目标资源的校验值复用其他区服文件。版本号和文件大小仅用于候选筛选。
    /// </summary>
    private async Task<int> ReuseInstalledServersAsync(ChunkDownloadPlan plan, CancellationToken ct,
        bool includeFinished = true, IEnumerable<string>? sourcePaths = null)
    {
        if (!_session.Data.EnableHardLinkReuse || (!includeFinished && plan.Files.All(file => file.IsFinished)))
        {
            ReuseSummary = "";
            return 0;
        }
        State = GameInstallState.Verifying;
        StatusText = "正在查找可复用的区服资源…";
        var result = await CrossServerReuseService.ReuseAsync(plan,
            sourcePaths ?? FindReusableInstallations(plan.GameBiz, plan.InstallPath).Select(source => source.Path),
            text => StatusText = text, ct, includeFinished);
        Logger.Info($"Cross-server reuse: {result.LinkedFiles} links, saved {FormatBytes(result.SavedDownloadBytes)}", "Install");
        ReuseSummary = result.LinkedFiles == 0 ? "" : $"跨服复用 {result.LinkedFiles} 个文件，对应 {FormatBytes(result.SavedDownloadBytes)} 分片";
        if (HasReusedResources) StatusText = ReuseSummary;
        ProgressPercent = 0;
        return result.LinkedFiles;
    }


    private sealed record ReuseSource(string GameBiz, string Path);

    private List<ReuseSource> FindReusableInstallations(string gameBiz, string installPath)
    {
        if (!_session.Data.EnableHardLinkReuse || GameProfiles.FindById(new GameBiz(gameBiz).Game) is not { } profile) return new();
        try
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath));
            var root = Path.GetPathRoot(target);
            if (string.IsNullOrEmpty(root) || !new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return new();

            // 安装、更新和修复共用来源选择。版本只用于排序，实际复用仍要校验目标清单。
            return profile.GetSupportedServers()
                .Where(biz => !string.Equals(biz.Value, gameBiz, StringComparison.OrdinalIgnoreCase))
                .SelectMany(biz => GetKnownGamePathCandidates(_session.Data, profile, biz.Server)
                    .Where(path => !path.Equals(target, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetPathRoot(path), root, StringComparison.OrdinalIgnoreCase))
                    .Where(path =>
                    {
                        var (product, server) = GameSearchService.ReadInstalledIdentity(path);
                        return (product == null || string.Equals(product, biz.Game, StringComparison.OrdinalIgnoreCase)) && biz.MatchesInstalledServer(server);
                    })
                    .Select(path => new ReuseSource(biz.Value, path)))
                .DistinctBy(source => source.Path, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(source => GameStateService.GetLocalVersion(source.Path)).ToList();
        }
        catch (IOException) { return new(); }
        catch (UnauthorizedAccessException) { return new(); }
        catch (ArgumentException) { return new(); }
    }

    private async Task<SophonPatchService.UpdateResult> RunPatchesAsync(GameBranchPackageInfo branch, string localVersion,
        ChunkDownloadPlan plan, SophonResourceSelection selection, CancellationToken ct)
    {
        var hasUnfinishedFiles = plan.Files.Any(file => !file.IsFinished);
        State = hasUnfinishedFiles ? GameInstallState.Downloading : GameInstallState.Verifying;
        _totalBytes = 0; _downloadedBytes = 0;
        if (hasUnfinishedFiles) StartSpeedTracking();
        try
        {
            return await SophonPatchService.RunAsync(plan.GameBiz, branch, localVersion, plan, selection,
                text => StatusText = text, ct, (done, total) =>
                {
                    _totalBytes = total;
                    ReportBytes(done - _downloadedBytes);
                });
        }
        finally { StopSpeedTracking(); }
    }

    private async Task CleanupObsoleteResourcesAsync(ChunkDownloadPlan plan,
        IEnumerable<Models.Sophon.PatchTarget>? patchDeletes, CancellationToken ct)
    {
        StatusText = "正在清理旧版本资源...";
        var config = await HoYoPlayApiService.GetDeprecatedFileConfigAsync(plan.GameBiz, ct);
        var removed = await GameResourceCleanup.ApplyAsync(plan,
            config?.Files ?? new List<DeprecatedFile>(), patchDeletes, ct);
        Logger.Info($"Removed {removed} obsolete resources", "Install");
    }

    private async Task CommitGameVersionAsync(string gameBiz, string installPath, string? version, string? sdkVersion,
        IEnumerable<string> installedLanguages, CancellationToken ct)
    {
        await WriteVoiceStateAsync(gameBiz, installPath, installedLanguages, ct);
        ct.ThrowIfCancellationRequested();
        SetGameConfigIni(gameBiz, installPath, version, sdkVersion);
    }

    private async Task WriteVoiceStateAsync(string gameBiz, string installPath, IEnumerable<string> installedLanguages, CancellationToken ct)
    {
        var names = installedLanguages.Distinct(StringComparer.OrdinalIgnoreCase).Select(VoicePackageRecords.NormalizeField)
            .Select(field => field switch
            {
                "zh-cn" => "Chinese",
                "en-us" => "English(US)",
                "ja-jp" => "Japanese",
                "ko-kr" => "Korean",
                _ => null,
            }).OfType<string>().ToArray();
        if (names.Length == 0) return;
        var config = _activeGameConfig ??= await HoYoPlayApiService.GetGameConfigAsync(gameBiz, ct);
        var relativePath = VoicePackageRecords.GetRelativePath(gameBiz, config);
        if (relativePath == null) return;
        var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, relativePath);
        if (path == null || !CrossServerReuseService.IsSafePath(installPath, path))
            throw new IOException("官方语音配置路径无效。");
        var existing = File.Exists(path) ? await File.ReadAllLinesAsync(path, ct) : Array.Empty<string>();
        var languages = existing.Concat(names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.SequenceEqual(languages, StringComparer.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(temporary, languages, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { TryDeleteFile(temporary); }
    }

    private void SetGameConfigIni(string gameBiz, string installPath, string? version, string? sdkVersion = null)
    {
        try
        {
            var cp = Path.Combine(installPath, "config.ini");
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(cp))
                foreach (var line in File.ReadAllLines(cp))
                { if (line.StartsWith("[") || string.IsNullOrWhiteSpace(line)) continue; var i = line.IndexOf('='); if (i > 0) d[line[..i].Trim()] = line[(i + 1)..].Trim(); }
            d["game_version"] = version ?? "";
            d.Remove("predownload");
            var channel = GameProfiles.FindChannel(gameBiz) ?? throw new InvalidOperationException("未登记安装区服。");
            var biz = channel.Biz;
            // 国际服 config.ini 使用子渠道 0，HoYoPlay 的渠道 SDK 请求仍使用模块登记值。
            d["channel"] = channel.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture);
            d["sub_channel"] = (biz.IsGlobalServer() ? 0 : channel.SubChannel).ToString(System.Globalization.CultureInfo.InvariantCulture);
            d["cps"] = biz.IsBilibili() ? "bilibili" : biz.IsGlobalServer() ? "hoyoverse" : "mihoyo";
            d["sdk_version"] = sdkVersion ?? d.GetValueOrDefault("sdk_version", "");
            d["game_biz"] = channel.HoYoPlayBiz;
            var sb = new StringBuilder(); sb.AppendLine("[General]");
            foreach (var kv in d) sb.AppendLine($"{kv.Key}={kv.Value}");
            var temporary = cp + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, sb.ToString());
                File.Move(temporary, cp, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception ex) { throw new IOException("无法保存游戏版本配置。", ex); }
    }

    private async Task CompletePredownloadAsync(
        string gameBiz,
        string installPath,
        string? localVersion,
        string? targetVersion,
        GameDownloadMode mode,
        IEnumerable<PredownloadCacheEntry> cacheEntries,
        IReadOnlyCollection<string> languages,
        CancellationToken ct)
    {
        StopSpeedTracking();
        StatusText = "正在确认预下载缓存…";
        State = GameInstallState.Verifying;
        var entries = cacheEntries.DistinctBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var entry in entries)
        {
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RelativePath);
            if (path == null || !CrossServerReuseService.IsSafePath(installPath, path) ||
                !await FileHashing.MatchesAsync(path, entry.Size, entry.MD5, ct))
                throw new IOException("预下载资源缺失或校验失败。");
        }

        if (entries.Count == 0)
            throw new IOException("预下载没有生成可验证的缓存文件，已拒绝写入完成标记。");

        ct.ThrowIfCancellationRequested();
        PredownloadMarkerService.Commit(new PredownloadMarker
        {
            GameBiz = gameBiz,
            InstallPath = GameInstallCoordinator.NormalizePath(installPath),
            LocalVersion = localVersion ?? "",
            TargetVersion = targetVersion ?? "",
            Mode = mode,
            UsesSophonCacheIds = mode == GameDownloadMode.Patch,
            Languages = languages.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
            Entries = entries,
        });
        StatusText = "预下载完成";
        ProgressPercent = 100;
        State = GameInstallState.Finished;
    }

    private static void CleanupTempFiles(string installPath)
    {
        try
        {
            var files = Directory.EnumerateFiles(installPath, "*_tmp", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            });
            foreach (var file in files)
            {
                var folder = Path.GetRelativePath(installPath, file).Split(Path.DirectorySeparatorChar)[0];
                if (!folder.Equals("ldiff", StringComparison.OrdinalIgnoreCase) &&
                    !folder.Equals("chunk", StringComparison.OrdinalIgnoreCase))
                    TryDeleteFile(file);
            }
        }
        catch (IOException ex) { Logger.Debug(ex.Message, "Install"); }
        catch (UnauthorizedAccessException ex) { Logger.Debug(ex.Message, "Install"); }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static string? ResolveSafeChildPath(string rootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return null;

        var root = Path.GetFullPath(rootPath);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }
}
