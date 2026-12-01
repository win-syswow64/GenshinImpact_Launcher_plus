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
    // 根据目标语音仓安装资源，并记录已安装的语言。
    /// <summary>
    /// Download a specific audio language pack and hard-link to all server versions.
    /// </summary>
    public async Task DownloadAudioPackAsync(string gameBiz, string installPath, string audioField, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Audio, gameBiz, installPath, audioField, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Audio, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Audio, gameBiz, installPath);
        _activeAudioField = audioField;
        ReuseSummary = "";
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Preparing;
        StatusText = $"正在获取 {audioField} 音频包清单...";
        ErrorText = "";

        try
        {
            audioField = VoicePackageRecords.NormalizeField(audioField)
                ?? throw new ArgumentException("不支持该语音语言。", nameof(audioField));
            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token)
                ?? throw new IOException("请先安装游戏，再添加语音包。");
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            _activeGameConfig = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
            var plan = branch?.Main is { } main && Version.TryParse(main.Tag, out var latest) && latest == localVersion
                ? await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, main, installPath, "",
                    status => { StatusText = status; }, token, includeAudioManifests: true,
                    audioManifestFields: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { audioField },
                    selection: await SophonResourceSelection.ReadAsync(main, installPath, _activeGameConfig, token),
                    audioOnly: true)
                : null;
            var audioFiles = plan?.Files.Where(f => HoYoPlayApiService.GetAudioManifestLanguage(f.ManifestField) == audioField).ToList();
            if (plan == null || audioFiles is not { Count: > 0 })
            {
                await InstallStandaloneVoicePackageAsync(gameBiz, installPath, audioField, localVersion, token);
                return;
            }
            _activeLease?.SetVersions(GameStateService.GetLocalVersion(installPath)?.ToString(), plan.Version);

            var audioPlan = new ChunkDownloadPlan
            {
                GameBiz = gameBiz,
                InstallPath = installPath,
                Version = plan.Version,
                Files = audioFiles,
                TotalFiles = audioFiles.Count,
                TotalChunks = audioFiles.Sum(f => f.Chunks.Count),
            };
            int localMatched = await MarkLocalFilesAsync(audioPlan, installPath, token);
            if (localMatched > 0)
                Logger.Info($"Audio {audioField}: local matched {localMatched}/{audioFiles.Count}", "Install");

            await ReuseInstalledServersAsync(audioPlan, token);

            var toDownload = audioFiles.Where(f => !f.IsFinished).ToList();
            if (toDownload.Count == 0)
            {
                await WriteVoiceStateAsync(gameBiz, installPath, new[] { audioField }, token);
                State = GameInstallState.Finished; StatusText = $"{audioField} 语音包校验完成";
                ProgressPercent = 100; return;
            }

            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            InstallSpaceService.EnsureEnough(InstallSpaceService.EstimateChunkRemainder(audioPlan));
            _totalBytes = remainingBytes; _downloadedBytes = 0;
            StatusText = $"正在下载 {audioField} ({FormatBytes(remainingBytes)})...";
            State = GameInstallState.Downloading;
            StartSpeedTracking();

            int dlDone = 0;
            await RunParallelWithCancelAsync(toDownload, token, async (file, ct2) =>
            {
                var httpClient = _httpClients[Environment.CurrentManagedThreadId % _httpClients.Length];
                await DownloadChunksToFileAsync(httpClient, file, ct2);
                file.IsFinished = true;
                Interlocked.Increment(ref dlDone);
            });

            if (token.IsCancellationRequested) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); return; }

            StopSpeedTracking();
            await WriteVoiceStateAsync(gameBiz, installPath, new[] { audioField }, token);
            State = GameInstallState.Finished; StatusText = $"{audioField} 音频包安装完成"; ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Audio download failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    private async Task InstallStandaloneVoicePackageAsync(string gameBiz, string installPath, string field, Version localVersion, CancellationToken ct)
    {
        var resource = (await HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct))?.Main?.Major;
        if (resource == null || !Version.TryParse(resource.Version, out var available) || available != localVersion)
            throw new IOException("没有与本地游戏版本匹配的语音包，请先更新游戏。");
        var packages = resource.AudioPackages?.Where(p => p.Language is { Length: > 0 } language &&
            VoicePackageRecords.NormalizeField(language) == field).ToArray();
        if (packages is not { Length: > 0 }) throw new IOException($"当前版本未提供 {field} 语音包。");
        var cache = Path.Combine(installPath, ".glp-audio-cache", field);
        if (!CrossServerReuseService.IsSafePath(installPath, cache)) throw new IOException("语音包缓存路径无效。");
        Directory.CreateDirectory(cache);
        var archives = new List<string>(packages.Length);
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(installPath, packages.Sum(p => p.Size),
            packages.Sum(p => Math.Max(0, p.DecompressedSize))));
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(p => p.Size);
        _downloadedBytes = 0;
        StartSpeedTracking();
        foreach (var package in packages)
        {
            var path = Path.Combine(cache, GetPackageFileName(package));
            if (!CrossServerReuseService.IsSafePath(installPath, path)) throw new IOException("语音包缓存路径无效。");
            await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
            archives.Add(path);
        }
        StopSpeedTracking();
        State = GameInstallState.Extracting;
        StatusText = $"正在安装 {field} 语音包…";
        await ArchiveInstallService.ExtractAsync(archives, installPath, ct, applyDiff: false);
        await WriteVoiceStateAsync(gameBiz, installPath, new[] { field }, ct);
        foreach (var archive in archives) TryDeleteFile(archive);
        State = GameInstallState.Finished;
        StatusText = $"{field} 语音包安装完成";
        ProgressPercent = 100;
    }

    public static List<AudioPackInfo> GetAudioPackStatus(string installPath, GameProfile? profile = null, GameBiz? biz = null)
        => GetAudioPackStatus(installPath, profile, biz, null);

    /// <summary>Reads the official voice record when present, with a fallback for older installs.</summary>
    internal static List<AudioPackInfo> GetAudioPackStatus(string installPath, GameProfile? profile, GameBiz? biz,
        GameLaunchConfig? config)
    {
        var packs = new[]
        {
            new AudioPackDefinition("zh-cn", "Chinese (zh-cn)", "Audio_Chinese_pkg_version", "Cn", new[] { "Chinese(PRC)", "Chinese", "zh-cn", "zh_cn" }),
            new AudioPackDefinition("en-us", "English (en-us)", "Audio_English(US)_pkg_version", "En", new[] { "English(US)", "English", "en-us", "en_us" }),
            new AudioPackDefinition("ja-jp", "Japanese (ja-jp)", "Audio_Japanese_pkg_version", "Jp", new[] { "Japanese", "ja-jp", "ja_jp" }),
            new AudioPackDefinition("ko-kr", "Korean (ko-kr)", "Audio_Korean_pkg_version", "Kr", new[] { "Korean", "ko-kr", "ko_kr" }),
        };
        var installed = VoicePackageRecords.ReadInstalledLanguages(installPath, biz?.Value, config);
        if (installed != null) return BuildStatus(installed);
        installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dataDirs = GetAudioScanDataDirs(installPath, profile, biz).ToArray();
        foreach (var pack in packs)
        {
            if (dataDirs.Prepend(installPath).Any(root => HasAudioPackageFiles(installPath, root, pack.PackageVersionFileName)))
                installed.Add(pack.Field);
        }

        var search = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 10,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var audioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pck", ".bnk", ".wem", ".blk", ".acb", ".awb", ".ogg", ".opus", ".wav", ".pkg",
        };
        string[] audioDirectories =
        {
            "StreamingAssets/Audio", "StreamingAssets/AudioAssets", "StreamingAssets/AudioPackage",
            "Persistent/Audio", "Persistent/AudioAssets",
        };
        foreach (string dataDir in dataDirs)
        foreach (string subdir in audioDirectories)
        {
            if (installed.Count == packs.Length) break;
            string root = Path.Combine(dataDir, subdir);
            if (!Directory.Exists(root) || !CrossServerReuseService.IsSafePath(installPath, root)) continue;
            bool isZenless = Path.GetFileName(dataDir).Equals("ZenlessZoneZero_Data", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*", search))
                {
                    if (!audioExtensions.Contains(Path.GetExtension(file))) continue;
                    string relative = Path.GetRelativePath(root, file);
                    var zenlessFolder = isZenless ? GetZenlessVoiceFolder(relative) : null;
                    foreach (var pack in packs)
                    {
                        if (installed.Contains(pack.Field) ||
                            (!string.Equals(zenlessFolder, pack.ShortFolder, StringComparison.OrdinalIgnoreCase)
                             && !ContainsAudioMarker(relative, pack.FileMarkers))) continue;
                        if (new FileInfo(file).Length > 0) installed.Add(pack.Field);
                    }
                    if (installed.Count == packs.Length) break;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return BuildStatus(installed);

        List<AudioPackInfo> BuildStatus(HashSet<string> languages) => packs.Select(pack => new AudioPackInfo
        {
            Field = pack.Field, DisplayName = pack.DisplayName, IsInstalled = languages.Contains(pack.Field),
        }).ToList();
    }

    private static IEnumerable<string> GetAudioScanDataDirs(string installPath, GameProfile? profile, GameBiz? biz)
    {
        var names = new[] { "YuanShen_Data", "GenshinImpact_Data", "StarRail_Data", "ZenlessZoneZero_Data", "BH3_Data" };
        if (profile != null && biz != null) names = new[] { profile.GetDataFolder(biz.Value) };
        return names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => Path.Combine(installPath, name)).Where(Directory.Exists);
    }

    private sealed record AudioPackDefinition(string Field, string DisplayName, string PackageVersionFileName,
        string ShortFolder, string[] FileMarkers);

    private static string? GetZenlessVoiceFolder(string relativePath)
    {
        // The base package ships External_* and placeholder packs for languages
        // that were never installed. A numbered .pck belongs to the voice data.
        string stem = Path.GetFileNameWithoutExtension(relativePath);
        return Path.GetExtension(relativePath).Equals(".pck", StringComparison.OrdinalIgnoreCase) &&
            stem.Length > 0 && stem.All(char.IsAsciiDigit)
            ? Path.GetFileName(Path.GetDirectoryName(relativePath)) : null;
    }

    private static bool HasAudioPackageFiles(string installPath, string markerRoot, string packageVersionFileName)
    {
        var manifest = Path.Combine(markerRoot, packageVersionFileName);
        if (!File.Exists(manifest) || !CrossServerReuseService.IsSafePath(installPath, manifest)) return false;
        try
        {
            foreach (string row in File.ReadLines(manifest).Take(16))
            {
                var entry = System.Text.Json.JsonSerializer.Deserialize<Models.HoYoPlay.PkgVersionItem>(row);
                if (entry == null || string.IsNullOrWhiteSpace(entry.RemoteName) || entry.FileSize <= 0) continue;
                var resource = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RemoteName);
                if (resource != null && CrossServerReuseService.IsSafePath(installPath, resource)
                    && File.Exists(resource) && new FileInfo(resource).Length == entry.FileSize)
                    return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Text.Json.JsonException) { }
        return false;
    }

    private static bool ContainsAudioMarker(string value, string[] markers)
    {
        foreach (string marker in markers)
        {
            int start = 0;
            while ((start = value.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = start + marker.Length;
                if ((start == 0 || !char.IsLetterOrDigit(value[start - 1])) &&
                    (end == value.Length || !char.IsLetterOrDigit(value[end]))) return true;
                start = end;
            }
        }
        return false;
    }

    private static string FormatSpeed(long bps) { const double KB = 1024, MB = 1024 * 1024; return bps >= MB ? $"{bps / MB:F1} MB/s" : bps >= KB ? $"{bps / KB:F1} KB/s" : $"{bps} B/s"; }
    private static string FormatBytes(long b) { const double KB = 1024, MB = 1024 * 1024, GB = 1024.0 * 1024 * 1024; return b >= GB ? $"{b / GB:F2} GB" : b >= MB ? $"{b / MB:F1} MB" : b >= KB ? $"{b / KB:F1} KB" : $"{b} B"; }
    private static string FormatRemainingTime(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0 || bytesPerSecond <= 0) return "";
        var seconds = Math.Min(remainingBytes / bytesPerSecond, TimeSpan.MaxValue.TotalSeconds);
        var remaining = TimeSpan.FromSeconds(seconds);
        return remaining.TotalDays >= 1
            ? $"{(int)remaining.TotalDays}.{remaining:hh\\:mm\\:ss}"
            : remaining.ToString(@"hh\:mm\:ss");
    }
}
