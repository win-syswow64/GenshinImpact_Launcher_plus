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
    // 处理官方仍发布的归档和单文件资源，以及渠道 SDK。
    private async Task<GameDownloadMode> ResolvePreferredDownloadModeAsync(string gameBiz, CancellationToken ct)
    {
        var preference = GameDownloadModeResolver.Parse(_session.Data.GetDownloadMode(gameBiz));
        var config = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, ct);
        _activeGameConfig = config;
        if (preference != GameDownloadMode.Auto)
            return preference;

        var official = GameDownloadModeResolver.Parse(config?.DefaultDownloadMode);
        return official == GameDownloadMode.Auto ? GameDownloadMode.Chunk : official;
    }

    internal sealed record PackageResourceSelection(
        GamePackageResourceInfo Resource,
        string? SourceVersion,
        string TargetVersion);

    internal static PackageResourceSelection? SelectPackageResource(
        GamePackageInfo release, bool predownload, string? localVersion)
    {
        var version = predownload ? release.PreDownload : release.Main;
        var targetVersion = version?.Major?.Version;
        if (version == null || version.Major == null || string.IsNullOrWhiteSpace(targetVersion)) return null;
        if (!string.IsNullOrWhiteSpace(localVersion))
        {
            var patch = version.Patches?.FirstOrDefault(x =>
                string.Equals(x.Version, localVersion, StringComparison.OrdinalIgnoreCase));
            if (patch != null)
                return new PackageResourceSelection(patch, localVersion, targetVersion);
        }
        return new PackageResourceSelection(version.Major, null, targetVersion);
    }

    private static string GetPackageFileName(GamePackageFileInfo package)
    {
        if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new IOException("安装包地址无效。");
        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("安装包文件名无效。");
        return name;
    }

    private static List<GamePackageFileInfo> GetPackageFiles(GamePackageResourceInfo resource, IReadOnlySet<string> languages)
    {
        if (resource.GamePackages is not { Count: > 0 }) return new();
        var packages = resource.GamePackages
            .Concat((resource.AudioPackages ?? new List<GamePackageFileInfo>())
                .Where(x => x.Language is { Length: > 0 } language
                    && VoicePackageRecords.NormalizeField(language) is { } field && languages.Contains(field)))
            .DistinctBy(package => (package.Url, package.Size, package.MD5))
            .ToList();
        if (packages.Any(package => package.Size < 0 || string.IsNullOrWhiteSpace(package.Url))
            || packages.GroupBy(GetPackageFileName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new IOException("安装包清单缺少文件信息或包含同名文件。");
        return packages;
    }

    private static string BuildResourceDownloadUrl(string prefix, string path) =>
        prefix.TrimEnd('/') + "/" + string.Join('/', path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    private async Task<bool> InstallViaSingleFileModeAsync(
        string gameBiz, string installPath, bool predownload, CancellationToken ct)
    {
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, predownload, ct);
        if (release == null) return false;
        var localVersion = Operation == GameInstallOperation.Install ? null : GameStateService.GetLocalVersion(installPath)?.ToString();
        var languages = GetAudioManifestFields(gameBiz, installPath);
        // File lists identify the desired state, so read the full manifest and skip matching files locally.
        var resource = SelectPackageResource(release, predownload, null);
        if (resource == null || string.IsNullOrWhiteSpace(resource.Resource.ResListUrl)) return false;
        _activeLease?.SetVersions(localVersion, resource.TargetVersion);

        var resources = await HoYoPlayApiService.GetSingleFileResourcesAsync(gameBiz, resource.Resource, languages, ct);
        resources = resources
            .Where(x => !string.IsNullOrWhiteSpace(x.RemoteName) && x.FileSize >= 0)
            .ToList();
        if (resources.Count == 0) return false;

        var totalBytes = resources.Sum(x => x.FileSize);
        var hardLinkPath = predownload ? null : FindReusableInstallations(gameBiz, installPath).FirstOrDefault()?.Path;
        var reused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!predownload)
        {
            State = GameInstallState.Verifying;
            StatusText = "正在验证本地文件和硬链接复用…";
            foreach (var item in resources)
            {
                ct.ThrowIfCancellationRequested();
                var target = HoYoPlayApiService.ResolveSafeChildPath(installPath, item.RemoteName);
                if (target == null || !CrossServerReuseService.IsSafePath(installPath, target))
                    throw new IOException("资源清单包含无效路径。");
                bool matched = await FileHashing.MatchesAsync(target, item.FileSize, item.MD5, ct);
                if (!matched && hardLinkPath != null)
                {
                    var source = HoYoPlayApiService.ResolveSafeChildPath(hardLinkPath, item.RemoteName);
                    matched = source != null && await TryLinkDownloadAsync(installPath, target, hardLinkPath, source,
                        item.FileSize, item.MD5, ct);
                }
                if (matched) reused.Add(item.RemoteName);
            }
        }
        long additionalBytes = resources.Where(x => !reused.Contains(x.RemoteName)).Sum(x => x.FileSize);
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath,
            additionalBytes,
            predownload ? 0 : additionalBytes,
            cacheBytes: predownload ? additionalBytes : 0,
            predownloadOnly: predownload));

        State = GameInstallState.Downloading;
        StatusText = predownload ? "正在准备单文件预下载..." : "正在下载单文件资源...";
        _totalBytes = totalBytes;
        _downloadedBytes = 0;
        StartSpeedTracking();
        var cacheRoot = Path.Combine(installPath, ".glp-singlefile-cache");
        Directory.CreateDirectory(cacheRoot);
        var entries = new List<PredownloadCacheEntry>();
        try
        {
            foreach (var item in resources)
            {
                ct.ThrowIfCancellationRequested();
                var target = HoYoPlayApiService.ResolveSafeChildPath(installPath, item.RemoteName);
                var cachePath = HoYoPlayApiService.ResolveSafeChildPath(cacheRoot, item.RemoteName);
                if (target == null || cachePath == null || !CrossServerReuseService.IsSafePath(installPath, target)
                    || !CrossServerReuseService.IsSafePath(installPath, cachePath))
                    throw new IOException($"资源清单包含无效路径：{item.RemoteName}");
                if (reused.Contains(item.RemoteName)) { ReportBytes(item.FileSize); continue; }

                if (predownload)
                {
                    if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                        ReportBytes(item.FileSize);
                    else
                        await DownloadFileSimpleAsync(_httpClients[0], BuildResourceDownloadUrl(resource.Resource.ResListUrl, item.RemoteName),
                            cachePath, item.FileSize, item.MD5, ct);
                    entries.Add(new PredownloadCacheEntry
                    {
                        RelativePath = Path.GetRelativePath(installPath, cachePath).Replace(Path.DirectorySeparatorChar, '/'),
                        Size = item.FileSize,
                        MD5 = item.MD5,
                    });
                    continue;
                }

                if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                    ReportBytes(item.FileSize);
                else
                    await DownloadFileSimpleAsync(_httpClients[0], BuildResourceDownloadUrl(resource.Resource.ResListUrl, item.RemoteName),
                            cachePath, item.FileSize, item.MD5, ct);

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(cachePath, target, true);
            }

            if (predownload)
            {
                PredownloadMarkerService.Commit(new PredownloadMarker
                {
                    GameBiz = gameBiz,
                    InstallPath = GameInstallCoordinator.NormalizePath(installPath),
                    LocalVersion = localVersion ?? "",
                    TargetVersion = resource.TargetVersion,
                    Mode = GameDownloadMode.SingleFile,
                    Languages = languages.ToList(),
                    Entries = entries,
                });
                State = GameInstallState.Finished;
                StatusText = "预下载完成";
            }
            else
            {
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, ct);
                await CommitGameVersionAsync(gameBiz, installPath, resource.TargetVersion, sdkVersion, languages, ct);
                PredownloadMarkerService.Clear(installPath);
                try { if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, true); } catch { }
                State = GameInstallState.Finished;
                StatusText = Operation == GameInstallOperation.Update ? "更新完成" : "安装完成";
            }
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }
    }

    private async Task<bool> PreDownloadViaPackageModeAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, true, ct);
        var localVersion = GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = release == null ? null : SelectPackageResource(release, true, localVersion);
        if (selection == null) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        var languages = GetAudioManifestFields(gameBiz, installPath);
        selection = EnsureVoicePackages(release!, selection, true, gameBiz, installPath, languages);
        var packages = GetPackageFiles(selection.Resource, languages);
        if (packages.Count == 0) return false;
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath, packages.Sum(x => x.Size), 0, cacheBytes: packages.Sum(x => x.Size), predownloadOnly: true));

        var cacheDir = Path.Combine(installPath, ".glp-package-cache");
        Directory.CreateDirectory(cacheDir);
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(x => Math.Max(0, x.Size));
        _downloadedBytes = 0;
        StartSpeedTracking();
        try
        {
            var entries = new List<PredownloadCacheEntry>();
            foreach (var package in packages)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(cacheDir, GetPackageFileName(package));
                await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
                entries.Add(new PredownloadCacheEntry
                {
                    RelativePath = Path.GetRelativePath(installPath, path).Replace(Path.DirectorySeparatorChar, '/'),
                    Size = package.Size,
                    MD5 = package.MD5,
                });
            }
            PredownloadMarkerService.Commit(new PredownloadMarker
            {
                GameBiz = gameBiz,
                InstallPath = GameInstallCoordinator.NormalizePath(installPath),
                LocalVersion = localVersion ?? "",
                TargetVersion = selection.TargetVersion,
                Mode = GameDownloadMode.CompressedPackage,
                Languages = languages.ToList(),
                Entries = entries,
            });
            State = GameInstallState.Finished;
            StatusText = "预下载完成";
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }
    }

    private async Task<bool> InstallViaPackageModeAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, false, ct);
        if (release == null) return false;
        var localVersion = Operation == GameInstallOperation.Install ? null : GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = SelectPackageResource(release, false, localVersion);
        if (selection == null) return false;
        var languages = GetAudioManifestFields(gameBiz, installPath);
        try
        {
            selection = EnsureVoicePackages(release, selection, false, gameBiz, installPath, languages);
            return await InstallPackageSelectionAsync(gameBiz, installPath, localVersion, selection, languages, ct);
        }
        catch (Exception ex) when (selection.SourceVersion != null && (ex is IOException or InvalidDataException or HttpRequestException))
        {
            var full = SelectPackageResource(release, false, null);
            if (full == null) throw;
            Logger.Warn($"增量安装包应用失败，改用完整包：{ex.Message}", "Install");
            return await InstallPackageSelectionAsync(gameBiz, installPath, localVersion, full, languages, ct);
        }
    }

    private static async Task<GamePackageInfo?> GetCurrentPackageReleaseAsync(
        string gameBiz, string installPath, bool predownload, CancellationToken ct)
    {
        var packageRequest = HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct);
        var branchRequest = HoYoPlayApiService.GetGameBranchAsync(gameBiz, ct);
        await Task.WhenAll(packageRequest, branchRequest).ConfigureAwait(false);
        var package = await packageRequest.ConfigureAwait(false);
        var branch = await branchRequest.ConfigureAwait(false);
        var packageVersion = (predownload ? package?.PreDownload : package?.Main)?.Major?.Version;
        var branchVersion = (predownload ? branch?.PreDownload : branch?.Main)?.Tag;
        var installedVersion = GameStateService.GetLocalVersion(installPath);
        if (IsCurrentPackageVersion(packageVersion, branchVersion, installedVersion, predownload)) return package;
        if (packageVersion != null)
            Logger.Info($"跳过过期安装包：{gameBiz}，包版本 {packageVersion}，分支版本 {branchVersion}，本地版本 {installedVersion}。", "Install");
        return null;
    }

    internal static bool IsCurrentPackageVersion(string? packageVersion, string? branchVersion, Version? installedVersion, bool predownload)
    {
        if (!Version.TryParse(packageVersion, out var package)) return false;
        if (installedVersion != null && (package < installedVersion || (predownload && package == installedVersion)))
            return false;
        // The legacy response has independent versioning. Never treat it as
        // the current game when the Sophon branch could not be confirmed.
        return Version.TryParse(branchVersion, out var branch) && package == branch;
    }

    private PackageResourceSelection EnsureVoicePackages(GamePackageInfo release, PackageResourceSelection selection,
        bool predownload, string gameBiz, string installPath, IReadOnlySet<string> languages)
    {
        if (selection.SourceVersion == null || languages.Count == 0) return selection;
        var full = SelectPackageResource(release, predownload, null);
        if (full == null) return selection;
        var installed = GetInstalledAudioManifestFields(gameBiz, installPath, _activeGameConfig);
        var patchLanguages = GetPackageFiles(selection.Resource, languages)
            .Where(p => !string.IsNullOrWhiteSpace(p.Language))
            .Select(p => VoicePackageRecords.NormalizeField(p.Language!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool needsFullVoice = GetPackageFiles(full.Resource, languages).Any(p => p.Language is { Length: > 0 } language
            && VoicePackageRecords.NormalizeField(language) is { } field && (!installed.Contains(field) || !patchLanguages.Contains(field)));
        return needsFullVoice ? full : selection;
    }

    private async Task<bool> InstallPackageSelectionAsync(string gameBiz, string installPath, string? localVersion,
        PackageResourceSelection selection, IReadOnlySet<string> languages, CancellationToken ct)
    {
        var packages = GetPackageFiles(selection.Resource, languages);
        if (packages.Count == 0 || selection.Resource.GamePackages?.Count is not > 0) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        string? hlPath = FindReusableInstallations(gameBiz, installPath).FirstOrDefault()?.Path;
        var cacheDir = Path.Combine(installPath, ".glp-package-cache");
        if (!CrossServerReuseService.IsSafePath(installPath, cacheDir)) throw new IOException("安装包缓存路径无效。");
        Directory.CreateDirectory(cacheDir);
        var cachedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        State = GameInstallState.Verifying;
        StatusText = "正在验证安装包缓存和硬链接复用…";
        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            var name = GetPackageFileName(pkg);
            var target = Path.Combine(cacheDir, name);
            if (!CrossServerReuseService.IsSafePath(installPath, target)) throw new IOException("安装包缓存路径无效。");
            bool matched = await SophonPatchService.MatchesAsync(target, pkg.Size, pkg.MD5, ct);
            if (!matched && hlPath != null)
                foreach (var source in new[] { Path.Combine(hlPath, name), Path.Combine(hlPath, ".glp-package-cache", name) })
                    if (await TryLinkDownloadAsync(installPath, target, hlPath, source, pkg.Size, pkg.MD5, ct))
                    { matched = true; break; }
            if (matched) cachedPackages.Add(name);
        }
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath, packages.Where(x => !cachedPackages.Contains(GetPackageFileName(x))).Sum(x => x.Size),
            packages.Sum(x => Math.Max(0, x.DecompressedSize))));
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(p => p.Size); _downloadedBytes = 0;
        StartSpeedTracking();
        try
        {
            foreach (var pkg in packages)
            {
                ct.ThrowIfCancellationRequested();
                var fn = GetPackageFileName(pkg);
                var dp = Path.Combine(cacheDir, fn);
                if (cachedPackages.Contains(fn)) { ReportBytes(pkg.Size); continue; }

                await DownloadFileSimpleAsync(_httpClients[0], pkg.Url, dp, pkg.Size, pkg.MD5, ct);
                ProgressPercent = (double)_downloadedBytes / _totalBytes * 100;
            }

            State = GameInstallState.Extracting; StatusText = "正在解压...";
            if (selection.SourceVersion == null)
                await ArchiveInstallService.ExtractAsync(packages.Select(GetCachedPath), installPath, ct, applyDiff: false);
            else
                foreach (var group in packages.GroupBy(pkg => pkg.Language ?? "", StringComparer.OrdinalIgnoreCase))
                    await ArchiveInstallService.ExtractAsync(group.Select(GetCachedPath), installPath, ct);
            var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, ct);
            await CommitGameVersionAsync(gameBiz, installPath, selection.TargetVersion, sdkVersion,
                packages.Select(package => package.Language).OfType<string>(), ct);
            PredownloadMarkerService.Clear(installPath);
            CleanupTempFiles(installPath);
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { }
            State = GameInstallState.Finished;
            StatusText = Operation == GameInstallOperation.Update ? "更新完成" : "安装完成";
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }

        string GetCachedPath(GamePackageFileInfo package) => Path.Combine(cacheDir, GetPackageFileName(package));
    }

    private async Task DownloadFileSimpleAsync(HttpClient hc, string url, string dest, long expected, string? md5, CancellationToken ct)
    {
        await ResumableDownloadService.DownloadAsync(
            hc, url, dest, expected, md5, ct, ReportBytes, DownloadLimiter.Shared, reusedProgress: ReportReusedBytes);
    }

    private async Task<string?> DownloadGameChannelSdkAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        try
        {
            var biz = new GameBiz(gameBiz);
            var profile = GameProfiles.FindById(biz.Game);
            var sdkPath = biz.IsBilibili() && profile?.BilibiliSdkPath is { } relative
                ? Path.Combine(installPath, profile.GetDataFolder(biz), relative) : null;
            var channelSdk = await HoYoPlayApiService.GetGameChannelSDKAsync(gameBiz, ct);
            if (channelSdk?.ChannelSDKPackage?.Url == null)
            {
                if (sdkPath != null && !File.Exists(sdkPath)) throw new IOException("未找到当前区服的渠道 SDK 安装包。");
                await DownloadWpfPackageAsync(gameBiz, installPath, ct);
                return null;
            }

            if ((sdkPath == null || File.Exists(sdkPath)) &&
                string.Equals(ReadConfigValue(installPath, "sdk_version"), channelSdk.Version, StringComparison.OrdinalIgnoreCase))
            {
                await DownloadWpfPackageAsync(gameBiz, installPath, ct);
                return channelSdk.Version;
            }

            StatusText = "正在下载渠道 SDK...";
            var fileName = Path.GetFileName(new Uri(channelSdk.ChannelSDKPackage.Url).AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "channel_sdk_pkg.zip";
            var packagePath = Path.Combine(installPath, fileName);

            await DownloadFileSimpleAsync(_httpClients[0], channelSdk.ChannelSDKPackage.Url, packagePath,
                channelSdk.ChannelSDKPackage.Size, channelSdk.ChannelSDKPackage.MD5, ct);

            StatusText = "正在解压渠道 SDK...";
            await ArchiveInstallService.ExtractAsync(new[] { packagePath }, installPath, ct, applyDiff: false);
            if (sdkPath != null && !File.Exists(sdkPath)) throw new IOException("渠道 SDK 解压后缺少登录文件。");
            TryDeleteFile(packagePath);
            Logger.Info($"Channel SDK installed: {gameBiz} {channelSdk.Version}", "Install");
            await DownloadWpfPackageAsync(gameBiz, installPath, ct);
            return channelSdk.Version;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Error($"DownloadGameChannelSdk failed: {ex}", "Install");
            throw;
        }
    }

    private async Task DownloadWpfPackageAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        try
        {
            var info = await HoYoPlayApiService.GetWPFPackagesAsync(gameBiz, ct);
            var package = info?.WPFPackage;
            if (package == null || string.IsNullOrWhiteSpace(package.Url) || string.IsNullOrWhiteSpace(package.Version))
                return;
            if (string.Equals(ReadConfigValue(installPath, "wpf_version"), package.Version, StringComparison.OrdinalIgnoreCase))
                return;

            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri))
                throw new IOException("WPF 包地址无效。");
            var name = Path.GetFileName(uri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(name)) name = "wpf_package.zip";
            var path = Path.Combine(installPath, name);
            _totalBytes = checked(_totalBytes + Math.Max(0, package.Size));
            StatusText = "正在下载 WPF 资源包...";
            await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
            State = GameInstallState.Extracting;
            await ArchiveInstallService.ExtractAsync(new[] { path }, installPath, ct, applyDiff: false);
            TryDeleteFile(path);
            SetConfigValue(installPath, "wpf_version", package.Version);
            Logger.Info($"WPF package installed: {gameBiz} {package.Version}", "Install");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Error($"DownloadWpfPackage failed: {ex}", "Install");
            throw;
        }
    }

    private static string? ReadConfigValue(string installPath, string key)
    {
        try
        {
            var path = Path.Combine(installPath, "config.ini");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadLines(path))
            {
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                if (string.Equals(line[..i].Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line[(i + 1)..].Trim();
            }
        }
        catch { }
        return null;
    }

    private static void SetConfigValue(string installPath, string key, string value)
    {
        var path = Path.Combine(installPath, "config.ini");
        var text = File.Exists(path) ? File.ReadAllText(path) : "[General]\r\n";
        var pattern = $"(?im)^\\s*{Regex.Escape(key)}\\s*=.*(?:\\r?\\n|$)";
        text = Regex.IsMatch(text, pattern)
            ? Regex.Replace(text, pattern, $"{key}={value}\r\n")
            : text.TrimEnd() + $"\r\n{key}={value}\r\n";
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, text); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
