using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

internal sealed record HomeBackground(string? Path, bool IsVideo = false, string? Overlay = null,
    string? Poster = null, string? OriginalVideo = null)
{
    internal static readonly HomeBackground Default = new(Path: null);
}

internal static class HomeBackgroundService
{
    private static readonly ConcurrentDictionary<(string GameBiz, string Selection, bool IsChina), (HomeBackground Background, DateTimeOffset At)> Cache = new();

    public static async Task<HomeBackground> LoadAsync(GameProfile profile, string gameBiz, string selected, string custom,
        string legacy, Func<HomeBackground, Task> showPreview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (string path in new[] { custom, legacy })
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return BackgroundService.IsVideoFile(path)
                    ? await PrepareVideoAsync(path, path, null, null).ConfigureAwait(false)
                    : new HomeBackground(path);

        var region = await ApiRegionService.GetCurrentRegionAsync(ct).ConfigureAwait(false);
        var key = (gameBiz, selected, region.IsChina);
        HomeBackground? cached = null;
        if (Cache.TryGetValue(key, out var previous) && File.Exists(previous.Background.Path))
        {
            cached = previous.Background;
            if (DateTimeOffset.UtcNow - previous.At < TimeSpan.FromMinutes(5)) return cached;
            await showPreview(cached).ConfigureAwait(false);
        }

        var backgrounds = await BackgroundService.FetchBackgroundsAsync(profile, gameBiz, region, ct).ConfigureAwait(false);
        foreach (var background in backgrounds.OrderByDescending(item => item.Id == selected))
        {
            ct.ThrowIfCancellationRequested();
            if (!background.IsVideo)
            {
                var image = await CacheFileAsync(background.Background?.Url).ConfigureAwait(false);
                if (image == null) continue;
                return Save(new HomeBackground(image));
            }
            if (string.IsNullOrWhiteSpace(background.Video?.Url)) continue;
            var posterRequest = CacheFileAsync(background.Background?.Url);
            var videoRequest = CacheFileAsync(background.Video.Url);
            var overlayRequest = CacheFileAsync(background.Theme?.Url);
            var poster = await posterRequest.ConfigureAwait(false);
            if (poster != null && cached == null)
                await showPreview(new HomeBackground(poster)).ConfigureAwait(false);
            var video = await videoRequest.ConfigureAwait(false);
            if (video != null)
                return Save(await PrepareVideoAsync(video, background.Video.Url, overlayRequest, poster).ConfigureAwait(false));
            await overlayRequest.ConfigureAwait(false);
            if (poster != null) return Save(new HomeBackground(poster));
        }
        return cached ?? HomeBackground.Default;

        Task<string?> CacheFileAsync(string? url) => string.IsNullOrWhiteSpace(url) || url.StartsWith("pack:", StringComparison.Ordinal)
            ? Task.FromResult<string?>(null)
            : BackgroundService.CacheBackgroundFileAsync(url, profile.Id, ct);

        async Task<HomeBackground> PrepareVideoAsync(string source, string sourceUrl, Task<string?>? overlay, string? poster)
        {
            string playable;
            try { playable = await BackgroundService.PreparePlayableVideoAsync(source, profile.Id, sourceUrl, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Helper.Logger.Warn($"背景视频播放缓存不可用：{ex.Message}", "BG");
                playable = source;
            }

            return new HomeBackground(playable, true, overlay == null ? null : await overlay.ConfigureAwait(false),
                poster, string.Equals(playable, source, StringComparison.OrdinalIgnoreCase) ? null : source);
        }

        HomeBackground Save(HomeBackground background)
        {
            Cache[key] = (background, DateTimeOffset.UtcNow);
            return background;
        }
    }
}
