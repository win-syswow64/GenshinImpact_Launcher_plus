using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

public static partial class HoYoPlayApiService
{
    internal static async Task<Models.Sophon.PatchManifest> GetPatchManifestAsync(SophonPatchManifestInfo manifest, CancellationToken ct)
    {
        var bytes = await GetBytesAsync(manifest.ManifestDownload.BuildUrl(manifest.Manifest.Id), TimeSpan.FromMinutes(2), ct);
        return Models.Sophon.PatchManifest.Parse(DecodeManifestBytes(bytes, manifest.ManifestDownload, manifest.Manifest));
    }
    private static async Task<List<T>?> GetInstallMetadataAsync<T>(string gameBiz, string api, string field,
        bool includeChannel, CancellationToken ct)
    {
        var launcher = HoYoPlayGameMap.GetLauncherId(gameBiz);
        var gameId = HoYoPlayGameMap.GetApiGameId(gameBiz);
        if (launcher == null || gameId == null) return null;
        try
        {
            var url = $"{HoYoPlayGameMap.GetApiBaseUrl(gameBiz)}{api}?launcher_id={launcher}&language=zh-cn&game_ids[]={gameId}";
            if (includeChannel)
            {
                var (channel, subChannel) = HoYoPlayGameMap.GetChannelInfo(gameBiz);
                url += $"&channel={channel}&sub_channel={subChannel}";
            }
            var json = await GetStringAsync(url, MetadataRequestTimeout, ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("retcode").GetInt32() != 0 ||
                !root.GetProperty("data").TryGetProperty(field, out var data)) return null;
            return data.Deserialize<List<T>>(_jsonOptions);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"{api}: {ex.Message}", "HoYoPlay"); return null; }
    }

    public static async Task<DeprecatedFileConfig?> GetDeprecatedFileConfigAsync(string gameBiz, CancellationToken ct = default)
        => (await GetInstallMetadataAsync<DeprecatedFileConfig>(gameBiz, "getGameDeprecatedFileConfigs",
            "deprecated_file_configs", true, ct))?.FirstOrDefault(x => x.Game?.Id == HoYoPlayGameMap.GetApiGameId(gameBiz));

    public static async Task<GameScanInfo?> GetGameScanInfoAsync(string gameBiz, CancellationToken ct = default)
        => (await GetInstallMetadataAsync<GameScanInfo>(gameBiz, "getGameScanInfo",
            "game_scan_info", false, ct))?.FirstOrDefault(x => x.GameId == HoYoPlayGameMap.GetApiGameId(gameBiz));

    public static async Task<GamePluginRelease?> GetGamePluginsAsync(string gameBiz, CancellationToken ct = default)
        => (await GetInstallMetadataAsync<GamePluginRelease>(gameBiz, "getGamePlugins",
            "plugin_releases", false, ct))?.FirstOrDefault(x => x.Game?.Id == HoYoPlayGameMap.GetApiGameId(gameBiz));

    public static async Task<SophonPatchBuild?> GetSophonPatchBuildAsync(string gameBiz, GameBranchPackageInfo branch, CancellationToken ct = default)
    {
        try
        {
            var url = $"{HoYoPlayGameMap.GetSophonBaseUrl(gameBiz)}getPatchBuild?branch={Uri.EscapeDataString(branch.Branch)}&package_id={Uri.EscapeDataString(branch.PackageId)}&password={Uri.EscapeDataString(branch.Password)}";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(MetadataRequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<HoYoApiResponse<SophonPatchBuild>>(json, _jsonOptions);
            return result?.Retcode == 0 ? result.Data : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"getPatchBuild: {ex.Message}", "HoYoPlay"); return null; }
    }
}
