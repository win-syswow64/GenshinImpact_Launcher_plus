using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;
using Microsoft.Win32;
using ZstdSharp;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// HoYoPlay API client with full Sophon chunk support.
/// </summary>
public static partial class HoYoPlayApiService
{
    private static readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, GameLauncherContent Content)> _gameContentCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<Task<GameLauncherContent>>> _gameContentRequests = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MetadataRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ContentRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset Timestamp, GameDXConfig? Config)> _dxCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<Task<GameDXConfig?>>> _dxRequests = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<Task<List<GPUInfo>>> _graphicsAdapters = new(() => Task.Run(ReadGraphicsAdapters));

    #region API Calls

    public static async Task<GameLaunchConfig?> GetGameConfigAsync(string gameBiz, CancellationToken ct = default)
    {
        var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (launcherId == null || gameId == null) return null;
        try
        {
            var url = $"{HoYoPlayGameMap.GetApiBaseUrl(gameBiz)}getGameConfigs?launcher_id={launcherId}&language=zh-cn&game_ids[]={gameId}";
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<HoYoApiResponse<GameConfigResponse>>(json, _jsonOptions);
            return response?.Retcode == 0
                ? response.Data?.LaunchConfigs?.FirstOrDefault(x => x.Game?.Id == gameId)
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Warn($"GetGameConfig: {ex.Message}", "HoYoPlay");
            return null;
        }
    }

    public static async Task<GameDXConfig?> GetDXConfigAsync(string gameBiz, IReadOnlyList<GPUInfo>? gpuInfo = null,
        CancellationToken ct = default)
    {
        if (gpuInfo != null) return await FetchDXConfigAsync(gameBiz, gpuInfo, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_dxCache.TryGetValue(gameBiz, out var cache) &&
            DateTimeOffset.UtcNow - cache.Timestamp < (cache.Config == null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(15)))
            return cache.Config;
        var request = _dxRequests.GetOrAdd(gameBiz,
            key => new Lazy<Task<GameDXConfig?>>(() => FetchCachedDXConfigAsync(key)));
        return await request.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<GameDXConfig?> FetchCachedDXConfigAsync(string gameBiz)
    {
        try
        {
            var adapters = await _graphicsAdapters.Value.ConfigureAwait(false);
            var result = await FetchDXConfigAsync(gameBiz, adapters, CancellationToken.None).ConfigureAwait(false);
            if (result == null && _dxCache.TryGetValue(gameBiz, out var previous)) result = previous.Config;
            _dxCache[gameBiz] = (DateTimeOffset.UtcNow, result);
            return result;
        }
        finally { _dxRequests.TryRemove(gameBiz, out _); }
    }

    internal static async Task<GameDXConfig?> GetDXConfigForLaunchAsync(string gameBiz, CancellationToken ct)
    {
        try { return await GetDXConfigAsync(gameBiz, ct: ct).WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return _dxCache.TryGetValue(gameBiz, out var cache) ? cache.Config : null; }
    }

    private static async Task<GameDXConfig?> FetchDXConfigAsync(string gameBiz, IReadOnlyList<GPUInfo> gpuInfo, CancellationToken ct)
    {
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (gameId is null) return null;
        var configs = await GetDXConfigsAsync(gameBiz, gpuInfo, ct).ConfigureAwait(false);
        return configs.FirstOrDefault(x => string.Equals(x.Game?.Id, gameId, StringComparison.OrdinalIgnoreCase));
    }

    private static List<GPUInfo> ReadGraphicsAdapters()
    {
        var adapters = new List<GPUInfo>();
        try
        {
            using var display = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (display is null) return adapters;
            foreach (var key in display.GetSubKeyNames().Where(name => name.Length == 4 && name.All(char.IsAsciiDigit)))
            {
                using var adapter = display.OpenSubKey(key);
                if (adapter?.GetValue("DriverDesc") is not string name || string.IsNullOrWhiteSpace(name)) continue;
                adapters.Add(new GPUInfo { Name = name.Trim(), DriverVersion = (adapter.GetValue("DriverVersion") as string)?.Trim() ?? "" });
            }
        }
        catch (Exception ex) { Logger.Debug($"GPU detection unavailable: {ex.GetType().Name}", "HoYoPlay"); }
        return adapters.DistinctBy(info => (info.Name, info.DriverVersion)).ToList();
    }

    public static async Task<List<GameDXConfig>> GetDXConfigsAsync(string gameBiz,
        IReadOnlyList<GPUInfo>? gpuInfo = null, CancellationToken ct = default)
    {
        var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (launcherId == null || gameId == null) return new List<GameDXConfig>();
        try
        {
            var url = $"{HoYoPlayGameMap.GetApiBaseUrl(gameBiz)}getDXConfigs?launcher_id={Uri.EscapeDataString(launcherId)}&language=zh-cn";
            var os = Environment.OSVersion.Version;
            var requestModel = new GetDXConfigsRequest
            {
                LauncherId = launcherId,
                GameIds = new List<string> { gameId },
                Language = "zh-cn",
                GpuInfo = gpuInfo?.ToList() ?? new List<GPUInfo>(),
                OSMajorVersion = os.Major.ToString(CultureInfo.InvariantCulture),
                OSMinorVersion = os.Minor.ToString(CultureInfo.InvariantCulture),
                OSBuildNumber = os.Build.ToString(CultureInfo.InvariantCulture),
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(MetadataRequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(requestModel, _jsonOptions), System.Text.Encoding.UTF8, "application/json"),
            };
            using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<HoYoApiResponse<GetDXConfigsResponse>>(json, _jsonOptions);
            return parsed?.Retcode == 0 ? parsed.Data?.DXConfigs ?? new List<GameDXConfig>() : new List<GameDXConfig>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Warn($"GetDXConfigs: {ex.Message}", "HoYoPlay");
            return new List<GameDXConfig>();
        }
    }

    public static async Task<GameAvailabilityInfo?> GetGameAvailabilityAsync(string gameBiz, CancellationToken ct = default)
    {
        var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (launcherId == null || gameId == null) return null;
        var contentBiz = gameBiz.EndsWith("_bilibili", StringComparison.OrdinalIgnoreCase)
            ? $"{gameBiz[..^"_bilibili".Length]}_cn" : gameBiz;
        try
        {
            var contentLauncherId = HoYoPlayGameMap.GetLauncherId(contentBiz) ?? launcherId;
            var contentGameId = HoYoPlayGameMap.GetApiGameId(contentBiz) ?? gameId;
            var url = $"{HoYoPlayGameMap.GetApiBaseUrl(contentBiz)}getGames?launcher_id={Uri.EscapeDataString(contentLauncherId)}&language=zh-cn";
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<HoYoApiResponse<GameInfoResponse>>(json, _jsonOptions);
            var game = response?.Retcode == 0
                ? response.Data?.Games?.FirstOrDefault(x => string.Equals(x.Id, contentGameId, StringComparison.OrdinalIgnoreCase))
                : null;
            if (game == null) return null;
            var status = game.DisplayStatus ?? "";
            var available = status.Equals("LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE", StringComparison.OrdinalIgnoreCase);
            var comingSoon = status.Equals("LAUNCHER_GAME_DISPLAY_STATUS_COMING_SOON", StringComparison.OrdinalIgnoreCase);
            var reservation = status.Equals("LAUNCHER_GAME_DISPLAY_STATUS_RESERVATION_ENABLED", StringComparison.OrdinalIgnoreCase);
            return new GameAvailabilityInfo(gameBiz, status, game.Reservation?.Link,
                game.Display?.Introduction, available, comingSoon, reservation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Warn($"GetGames: {ex.Message}", "HoYoPlay");
            return null;
        }
    }

    public static async Task<GameReservationContent?> GetGameReservationContentAsync(string gameBiz, CancellationToken ct = default)
    {
        var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (launcherId == null || gameId == null) return null;
        try
        {
            var url = $"{HoYoPlayGameMap.GetApiBaseUrl(gameBiz)}getGameReservationContent?launcher_id={Uri.EscapeDataString(launcherId)}&language=zh-cn&game_id={Uri.EscapeDataString(gameId)}";
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<HoYoApiResponse<GameReservationContent>>(json, _jsonOptions);
            return response?.Retcode == 0 ? response.Data : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Warn($"GetGameReservationContent: {ex.Message}", "HoYoPlay");
            return null;
        }
    }

    public static async Task<GamePackageInfo?> GetGamePackageAsync(string gameBiz, CancellationToken ct = default)
    {
        try
        {
            var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
            var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
            var baseUrl = HoYoPlayGameMap.GetApiBaseUrl(gameBiz);
            if (launcherId == null || gameId == null) return null;

            var url = $"{baseUrl}getGamePackages?launcher_id={launcherId}&language=zh-cn&game_ids[]={gameId}";
            Logger.Debug($"Fetching game package: {url}", "HoYoPlay");
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var resp = JsonSerializer.Deserialize<HoYoApiResponse<GamePackageResponse>>(json, _jsonOptions);
            if (resp?.Retcode != 0) { Logger.Warn($"GetGamePackage error: {resp?.Retcode} {resp?.Message}", "HoYoPlay"); return null; }
            return resp?.Data?.GamePackages?.FirstOrDefault(x => x.Game?.Id == gameId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"GetGamePackage: {ex.Message}", "HoYoPlay"); return null; }
    }

    public static async Task<GameBranchInfo?> GetGameBranchAsync(string gameBiz, CancellationToken ct = default)
    {
        try
        {
            var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
            var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
            var baseUrl = HoYoPlayGameMap.GetApiBaseUrl(gameBiz);
            if (launcherId == null || gameId == null) return null;

            var url = $"{baseUrl}getGameBranches?launcher_id={launcherId}&language=zh-cn&game_ids[]={gameId}";
            Logger.Debug($"Fetching game branch: {url}", "HoYoPlay");
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var resp = JsonSerializer.Deserialize<HoYoApiResponse<GameBranchResponse>>(json, _jsonOptions);
            if (resp?.Retcode != 0) { Logger.Warn($"GetGameBranch error: {resp?.Retcode} {resp?.Message}", "HoYoPlay"); return null; }
            return resp?.Data?.GameBranches?.FirstOrDefault(x => x.Game?.Id == gameId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"GetGameBranch: {ex.Message}", "HoYoPlay"); return null; }
    }

    public static async Task<(string? Latest, string? Predownload)> GetLatestVersionsAsync(string gameBiz, CancellationToken ct = default)
    {
        var branch = await GetGameBranchAsync(gameBiz, ct).ConfigureAwait(false);
        if (branch?.Main?.Tag != null) return (branch.Main.Tag, branch.PreDownload?.Tag);
        var package = await GetGamePackageAsync(gameBiz, ct).ConfigureAwait(false);
        if (package?.Main?.Major?.Version != null) return (package.Main.Major.Version, package.PreDownload?.Major?.Version);
        return (null, null);
    }

    /// <summary>
    /// Retrieves the current game's official HoYoPlay posts. This mirrors
    /// Starward's getGameContent flow and intentionally does not use the old
    /// third-party notice endpoint.
    /// </summary>
    public static async Task<GameLauncherContent> GetGameLauncherContentAsync(string gameBiz, CancellationToken ct = default)
    {
        // HoYoPlay does not return launcher content for the Bilibili channel.
        // The game news is shared with the Chinese official server, so use that
        // official identifier for both retrieval and cache lookup.
        var contentGameBiz = gameBiz.EndsWith("_bilibili", StringComparison.OrdinalIgnoreCase)
            ? $"{gameBiz[..^"_bilibili".Length]}_cn"
            : gameBiz;

        if (_gameContentCache.TryGetValue(contentGameBiz, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(5))
            return cached.Content;

        var request = _gameContentRequests.GetOrAdd(
            contentGameBiz,
            static key => new Lazy<Task<GameLauncherContent>>(
                () => FetchGameLauncherContentAndReleaseAsync(key),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return await request.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<GameLauncherContent> FetchGameLauncherContentAndReleaseAsync(string contentGameBiz)
    {
        try
        {
            return await FetchGameLauncherContentCoreAsync(contentGameBiz).ConfigureAwait(false);
        }
        finally
        {
            _gameContentRequests.TryRemove(contentGameBiz, out _);
        }
    }

    private static async Task<GameLauncherContent> FetchGameLauncherContentCoreAsync(string contentGameBiz)
    {
        try
        {
            var launcherId = HoYoPlayGameMap.GetLauncherId(contentGameBiz);
            var gameId = HoYoPlayGameMap.GetApiGameId(contentGameBiz);
            var baseUrl = HoYoPlayGameMap.GetApiBaseUrl(contentGameBiz);
            if (string.IsNullOrWhiteSpace(launcherId) || string.IsNullOrWhiteSpace(gameId))
                return new GameLauncherContent();

            var language = HoYoPlayGameMap.ToAppBiz(contentGameBiz) == GameBiz.petitplanet_global ? "en-us" : "zh-cn";
            var url = $"{baseUrl}getGameContent?launcher_id={launcherId}&language={language}&game_id={gameId}";
            Logger.Debug($"Fetching official game content: {url}", "HoYoPlay");
            var json = await GetStringAsync(url, ContentRequestTimeout, CancellationToken.None).ConfigureAwait(false);
            var result = ParseGameLauncherContent(json);
            var banners = result.Banners;
            var items = result.News;
            // Do not cache an empty response: the home-page retry action must
            // be able to recover immediately from a transient edge response.
            if (banners.Count > 0 || items.Count > 0)
                _gameContentCache[contentGameBiz] = (DateTimeOffset.UtcNow, result);
            return result;
        }
        catch (Exception ex)
        {
            Logger.Warn($"GetGameContent: {ex.Message}", "HoYoPlay");
            return _gameContentCache.TryGetValue(contentGameBiz, out var stale)
                ? stale.Content
                : new GameLauncherContent();
        }
    }

    /// <summary>Parses and filters official content without making a network request.</summary>
    public static GameLauncherContent ParseGameLauncherContent(string json)
    {
        try
        {
            var response = JsonSerializer.Deserialize<HoYoApiResponse<GameContentResponse>>(json, _jsonOptions);
            if (response?.Retcode != 0) return new GameLauncherContent();
            var content = response.Data?.Content;
            var items = (content?.Posts ?? new List<GameContentPost>())
                .Where(x => !string.IsNullOrWhiteSpace(x.Title) && IsSafeNewsLink(x.Link))
                .Select(x => new GameNewsItem
                {
                    Title = x.Title!.Trim(),
                    Link = x.Link!.Trim(),
                    Date = x.Date?.Trim() ?? "",
                    Category = GetNewsCategory(x.Type),
                }).ToList();
            var banners = (content?.Banners ?? new List<GameContentBanner>())
                .Select(x => x.Image)
                .Where(x => x != null && IsSafeImageUrl(x.Url) && IsSafeNewsLink(x.Link))
                .Select(x => new GameBannerItem { ImageUrl = x!.Url!.Trim(), Link = x.Link!.Trim() })
                .ToList();
            return new GameLauncherContent { Banners = banners, News = items };
        }
        catch (JsonException) { return new GameLauncherContent(); }
    }

    public static async Task<IReadOnlyList<GameNewsItem>> GetGameNewsAsync(string gameBiz, CancellationToken ct = default)
        => (await GetGameLauncherContentAsync(gameBiz, ct).ConfigureAwait(false)).News;

    private static bool IsSafeNewsLink(string? link) => Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsSafeImageUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string GetNewsCategory(string? type) => type switch
    {
        "POST_TYPE_ACTIVITY" => "活动",
        "POST_TYPE_ANNOUNCE" => "公告",
        "POST_TYPE_INFO" => "资讯",
        _ => "资讯",
    };

    public static async Task<GameChannelSdkInfo?> GetGameChannelSDKAsync(string gameBiz, CancellationToken ct = default)
    {
        try
        {
            var launcherId = HoYoPlayGameMap.GetLauncherId(gameBiz);
            var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
            var baseUrl = HoYoPlayGameMap.GetApiBaseUrl(gameBiz);
            if (launcherId == null || gameId == null) return null;

            var (channel, subChannel) = HoYoPlayGameMap.GetChannelInfo(gameBiz);
            var url = $"{baseUrl}getGameChannelSDKs?launcher_id={launcherId}&language=zh-cn&game_ids[]={gameId}&channel={channel}&sub_channel={subChannel}";
            Logger.Debug($"Fetching game channel SDK: {url}", "HoYoPlay");
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var resp = JsonSerializer.Deserialize<HoYoApiResponse<GameChannelSdkResponse>>(json, _jsonOptions);
            if (resp?.Retcode != 0) { Logger.Warn($"GetGameChannelSDK error: {resp?.Retcode} {resp?.Message}", "HoYoPlay"); return null; }
            return resp?.Data?.GameChannelSDKs?.FirstOrDefault(x => x.Game?.Id == gameId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"GetGameChannelSDK: {ex.Message}", "HoYoPlay"); return null; }
    }

    /// <summary>
    /// Get Sophon chunk build from downloader API
    /// </summary>
    public static async Task<SophonChunkBuildResponse?> GetSophonChunkBuildAsync(
        string gameBiz, GameBranchPackageInfo branchPackage, string tag = "", CancellationToken ct = default)
    {
        try
        {
            var sophonBase = HoYoPlayGameMap.GetSophonBaseUrl(gameBiz);
            var url = $"{sophonBase}getBuild?branch={Uri.EscapeDataString(branchPackage.Branch)}&package_id={Uri.EscapeDataString(branchPackage.PackageId)}&password={Uri.EscapeDataString(branchPackage.Password)}";
            if (!string.IsNullOrEmpty(tag)) url += $"&tag={Uri.EscapeDataString(tag)}";

            Logger.Debug("Fetching Sophon chunk build", "HoYoPlay");
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            var resp = JsonSerializer.Deserialize<HoYoApiResponse<SophonChunkBuildResponse>>(json, _jsonOptions);
            if (resp?.Retcode != 0) { Logger.Warn($"GetSophonChunkBuild error: {resp?.Retcode}", "HoYoPlay"); return null; }
            return resp?.Data;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"GetSophonChunkBuild: {ex.Message}", "HoYoPlay"); return null; }
    }

    /// <summary>
    /// Download and parse a Sophon manifest (protobuf, zstd-compressed)
    /// </summary>
    public static async Task<SophonChunkManifest?> DownloadChunkManifestAsync(
        SophonDownloadUrl manifestDownload, SophonManifestFileInfo manifestFile, CancellationToken ct = default)
    {
        try
        {
            var cacheDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "Cache", "manifest");
            Directory.CreateDirectory(cacheDir);
            var cacheFileName = Path.GetFileName(manifestFile.Id);
            if (string.IsNullOrWhiteSpace(cacheFileName)) return null;
            var cacheFile = Path.Combine(cacheDir, cacheFileName);

            if (File.Exists(cacheFile))
            {
                try
                {
                    return DecodeManifest(await File.ReadAllBytesAsync(cacheFile, ct).ConfigureAwait(false), manifestDownload, manifestFile, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger.Debug($"Ignoring invalid manifest cache: {ex.Message}", "Sophon");
                }
            }

            var url = manifestDownload.BuildUrl(manifestFile.Id);
            var data = await GetBytesAsync(url, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            var parsed = DecodeManifest(data, manifestDownload, manifestFile, ct);
            var temporary = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, data, ct);
                File.Move(temporary, cacheFile, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            Logger.Debug($"Manifest parsed: {manifestFile.Id} ({parsed.Chuncks.Count} files)", "Sophon");
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"DownloadChunkManifest failed: {ex.Message}", "Sophon");
            return null;
        }
    }

    internal static SophonChunkManifest DecodeManifest(byte[] data, SophonDownloadUrl download, SophonManifestFileInfo info,
        CancellationToken ct = default)
        => SophonChunkManifest.Parser.ParseFrom(DecodeManifestBytes(data, download, info, ct));

    internal static byte[] DecodeManifestBytes(byte[] data, SophonDownloadUrl download, SophonManifestFileInfo info,
        CancellationToken ct = default)
    {
        if (download.Encryption != 0)
            throw new InvalidDataException("Encrypted Sophon manifests are unsupported.");
        if (data.LongLength != info.CompressedSize)
            throw new InvalidDataException("Manifest download size mismatch.");
        using var input = new MemoryStream(data);
        using Stream decoded = download.Compression switch
        {
            0 => input,
            1 => new DecompressionStream(input),
            _ => throw new InvalidDataException("Unsupported Sophon compression."),
        };
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            Runtime.ResourceWork.Wait(ct);
            int read = decoded.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > info.UncompressedSize)
                throw new InvalidDataException("Manifest exceeds expected size.");
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        Runtime.ResourceWork.Wait(ct);
        if (bytes.LongLength != info.UncompressedSize ||
            !string.Equals(Convert.ToHexString(MD5.HashData(bytes)), info.Checksum, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Manifest checksum or size mismatch.");
        return bytes;
    }

    private static async Task<string> GetStringAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutSource.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
    }

    private static async Task<byte[]> GetBytesAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutSource.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(timeoutSource.Token).ConfigureAwait(false);
    }

    #endregion

    public static async Task<List<GamePackageFileInfo>> GetInstallPackagesAsync(string gameBiz, CancellationToken ct = default)
    {
        var package = await GetGamePackageAsync(gameBiz, ct);
        var result = new List<GamePackageFileInfo>();
        if (package?.Main?.Major?.GamePackages != null) result.AddRange(package.Main.Major.GamePackages);
        if (package?.Main?.Major?.AudioPackages != null) result.AddRange(package.Main.Major.AudioPackages);
        return result;
    }

    public static async Task<List<GamePackageFileInfo>> GetPredownloadPackagesAsync(string gameBiz, CancellationToken ct = default)
    {
        var package = await GetGamePackageAsync(gameBiz, ct);
        var result = new List<GamePackageFileInfo>();
        if (package?.PreDownload?.Major?.GamePackages != null) result.AddRange(package.PreDownload.Major.GamePackages);
        if (package?.PreDownload?.Major?.AudioPackages != null) result.AddRange(package.PreDownload.Major.AudioPackages);
        return result;
    }

    #region High-level methods

    /// <summary>
    /// Resolve the download plan for a game install/update/predownload.
    /// Returns a list of chunk download tasks with URLs, sizes, and target file paths.
    /// </summary>
    public static Task<ChunkDownloadPlan?> ResolveChunkDownloadPlanAsync(
        string gameBiz, GameBranchPackageInfo branchPackage, string installPath,
        string localVersionTag = "", Action<string>? statusCallback = null,
        CancellationToken ct = default, bool includeAudioManifests = false,
        IReadOnlySet<string>? audioManifestFields = null)
        => ResolveChunkDownloadPlanAsync(gameBiz, branchPackage, installPath, localVersionTag,
            statusCallback, ct, includeAudioManifests, audioManifestFields, null);

    internal static async Task<ChunkDownloadPlan?> ResolveChunkDownloadPlanAsync(
        string gameBiz, GameBranchPackageInfo branchPackage, string installPath,
        string localVersionTag, Action<string>? statusCallback, CancellationToken ct, bool includeAudioManifests,
        IReadOnlySet<string>? audioManifestFields, SophonResourceSelection? selection,
        GameBranchPackageInfo? localBranch = null, bool audioOnly = false)
    {
        var plan = new ChunkDownloadPlan { GameBiz = gameBiz, InstallPath = installPath };

        var sophonBuild = await GetSophonChunkBuildAsync(gameBiz, branchPackage, "", ct);
        if (sophonBuild == null || sophonBuild.Manifests == null)
        {
            Logger.Warn("Sophon build is null, falling back to package mode", "Sophon");
            return null;
        }

        plan.Version = sophonBuild.Tag ?? branchPackage.Tag;

        SophonChunkBuildResponse? localBuild = null;
        if (!string.IsNullOrWhiteSpace(localVersionTag) &&
            !string.Equals(localVersionTag, plan.Version, StringComparison.OrdinalIgnoreCase))
        {
            localBuild = await GetSophonChunkBuildAsync(gameBiz, localBranch ?? branchPackage, localVersionTag, ct);
            if (!string.Equals(localBuild?.Tag, localVersionTag, StringComparison.OrdinalIgnoreCase)) localBuild = null;
            Logger.Info(localBuild?.Manifests is null
                ? $"Local chunk build not available for {localVersionTag}"
                : $"Local chunk build loaded for {localVersionTag}", "Sophon");
        }

        var manifests = sophonBuild.Manifests
            .Where(manifest => selection?.Includes(manifest.CategoryId, manifest.MatchingField, includeAudioManifests,
                audioManifestFields, audioOnly) ?? ((!audioOnly || IsAudioManifest(manifest.MatchingField)) &&
                SophonResourceSelection.IncludesLanguage(manifest.MatchingField, includeAudioManifests, audioManifestFields))).ToList();
        int manifestIndex = 0;
        foreach (var manifest in manifests)
        {
            var mf = selection?.GetMatchingField(manifest.CategoryId, manifest.MatchingField) ?? manifest.MatchingField;
            manifestIndex++;
            statusCallback?.Invoke($"正在解析资源清单（{manifestIndex}/{manifests.Count}）…");
            Logger.Debug($"Processing manifest {manifestIndex}/{manifests.Count}: {mf} (files={manifest.Stats?.FileCount}, chunks={manifest.Stats?.ChunkCount})", "Sophon");

            var chunkManifest = await DownloadChunkManifestAsync(manifest.ManifestDownload, manifest.Manifest, ct);
            if (chunkManifest == null)
                throw new IOException($"无法读取资源清单：{mf}，请重试。");

            Dictionary<string, SophonChunkFile> localFiles = new(StringComparer.OrdinalIgnoreCase);
            if (localBuild?.Manifests?.FirstOrDefault(x => string.Equals(
                selection?.GetMatchingField(x.CategoryId, x.MatchingField) ?? x.MatchingField,
                mf, StringComparison.OrdinalIgnoreCase)) is SophonManifestInfo localManifest)
            {
                var localChunkManifest = await DownloadChunkManifestAsync(localManifest.ManifestDownload, localManifest.Manifest, ct);
                if (localChunkManifest != null)
                {
                    foreach (var localFile in localChunkManifest.Chuncks)
                    {
                        if (!localFile.IsFolder)
                            localFiles.TryAdd(localFile.File, localFile);
                    }
                }
            }

            if (manifest.ChunkDownload == null)
                throw new IOException($"资源清单缺少下载地址：{mf}");

            foreach (var file in chunkManifest.Chuncks)
            {
                if (file.IsFolder) continue;
                var fullPath = ResolveSafeChildPath(installPath, file.File);
                if (fullPath == null)
                {
                    throw new IOException($"资源清单包含无效路径：{file.File}");
                }
                if (selection?.IsRemoved(file.File, fullPath) == true) continue;

                var taskFile = new ChunkDownloadFile
                {
                    RelativePath = file.File,
                    FullPath = fullPath,
                    Size = file.Size > 0 ? file.Size : file.Chunks.Sum(c => c.UncompressedSize),
                    MD5 = file.Md5,
                    ManifestField = mf ?? "",
                    InstallPath = installPath,
                };

                localFiles.TryGetValue(file.File, out var localFile);
                Dictionary<string, SophonChunk> localChunkByMD5 = new(StringComparer.OrdinalIgnoreCase);
                if (localFile?.Chunks is not null)
                {
                    foreach (var localChunk in localFile.Chunks)
                    {
                        localChunkByMD5.TryAdd(localChunk.UncompressedMd5, localChunk);
                    }
                }

                foreach (var chunk in file.Chunks)
                {
                    var taskChunk = new ChunkInfo
                    {
                        Id = chunk.Id,
                        Url = manifest.ChunkDownload.BuildUrl(chunk.Id),
                        Offset = chunk.Offset,
                        CompressedSize = chunk.CompressedSize,
                        UncompressedSize = chunk.UncompressedSize,
                        CompressedMD5 = chunk.CompressedMd5,
                        UncompressedMD5 = chunk.UncompressedMd5,
                    };

                    if (localFile != null &&
                        localChunkByMD5.TryGetValue(chunk.UncompressedMd5, out var localChunk) &&
                        localChunk.UncompressedSize == chunk.UncompressedSize)
                    {
                        taskChunk.OriginalFileName = localFile.File;
                        taskChunk.OriginalFileFullPath = ResolveSafeChildPath(installPath, localFile.File) ?? "";
                        taskChunk.OriginalFileSize = localFile.Size;
                        taskChunk.OriginalFileOffset = localChunk.Offset;
                    }

                    taskFile.Chunks.Add(taskChunk);
                }

                plan.Files.Add(taskFile);
            }
        }

        if (plan.Files.Count == 0 && !audioOnly)
            throw new IOException("资源清单为空，无法继续安装或校验。");

        plan.TotalBytes = plan.Files.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
        plan.TotalUncompressedBytes = plan.Files.Sum(f => f.Size);
        plan.TotalFiles = plan.Files.Count;
        plan.TotalChunks = plan.Files.Sum(f => f.Chunks.Count);

        Logger.Info($"Chunk plan: {plan.TotalFiles} files, {plan.TotalChunks} chunks, {plan.TotalBytes / (1024 * 1024)} MB compressed", "Sophon");
        return plan;
    }

    #endregion

    internal static string? ResolveSafeChildPath(string rootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)
            || relativePath.IndexOfAny(new[] { ':', '\0', '*', '?', '"', '<', '>', '|' }) >= 0)
            return null;

        var root = Path.GetFullPath(rootPath);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    public static bool IsAudioManifest(string? matchingField)
        => GetAudioManifestLanguage(matchingField) != null;

    internal static string? GetAudioManifestLanguage(string? matchingField)
    {
        if (matchingField == null || matchingField.Length < 5 ||
            (matchingField.Length > 5 && matchingField[5] != '-')) return null;
        var language = matchingField[..5].ToLowerInvariant();
        return language is "zh-cn" or "en-us" or "ja-jp" or "ko-kr" ? language : null;
    }
}

// === Download plan models ===

public class ChunkDownloadPlan
{
    public string GameBiz { get; set; }
    public string InstallPath { get; set; }
    public string Version { get; set; }
    public List<ChunkDownloadFile> Files { get; set; } = new();
    public long TotalBytes { get; set; }
    public long TotalUncompressedBytes { get; set; }
    public int TotalFiles { get; set; }
    public int TotalChunks { get; set; }
}

public class ChunkDownloadFile
{
    public string InstallPath { get; set; }
    public string RelativePath { get; set; }
    public string FullPath { get; set; }
    public long Size { get; set; }
    public string MD5 { get; set; }
    public string ManifestField { get; set; } = "";
    public List<ChunkInfo> Chunks { get; set; } = new();
    public string HardLinkTarget { get; set; }
    public bool IsFinished { get; set; }
}

public class ChunkInfo
{
    public string Id { get; set; }
    public string Url { get; set; }
    public long Offset { get; set; }
    public long CompressedSize { get; set; }
    public long UncompressedSize { get; set; }
    public string CompressedMD5 { get; set; }
    public string UncompressedMD5 { get; set; }
    public string OriginalFileName { get; set; }
    public string OriginalFileFullPath { get; set; }
    public long OriginalFileSize { get; set; }
    public long OriginalFileOffset { get; set; }
}


