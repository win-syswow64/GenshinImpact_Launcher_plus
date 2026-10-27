using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;

namespace GenShin_Launcher_Plus.Service.Shell;

public sealed record BackgroundGalleryEntry(
    string Id,
    string Label,
    string ThumbnailUrl,
    string? VideoUrl,
    string? ImageUrl,
    bool IsVideo,
    string? ThemeUrl);

/// <summary>
/// Where the gallery gets backgrounds from. Abstracting it keeps the page free of
/// network code and lets the fixture drive the same flow with fixed entries.
/// </summary>
public interface IBackgroundSource
{
    Task<IReadOnlyList<BackgroundGalleryEntry>> LoadAsync(GameProfile profile, string gameBiz, CancellationToken ct);
    Task<string?> CacheAsync(string url, string gameId, CancellationToken ct);
    Task<string?> PrepareVideoAsync(string cachedPath, string gameId, string? sourceUrl, CancellationToken ct);
}

public sealed class ServiceBackgroundSource : IBackgroundSource
{
    public async Task<IReadOnlyList<BackgroundGalleryEntry>> LoadAsync(GameProfile profile, string gameBiz, CancellationToken ct)
    {
        var backgrounds = await BackgroundService.FetchBackgroundsAsync(profile, gameBiz, ct).ConfigureAwait(false);
        var result = new List<BackgroundGalleryEntry>(backgrounds.Count);
        for (int i = 0; i < backgrounds.Count; i++)
        {
            var background = backgrounds[i];
            string thumbnail = background.Background?.Url ?? background.Icon?.Url ?? "";
            result.Add(new BackgroundGalleryEntry(
                background.Id,
                background.IsVideo ? $"视频 {i + 1}" : $"图片 {i + 1}",
                thumbnail,
                background.Video?.Url,
                background.Background?.Url,
                background.IsVideo,
                background.Theme?.Url));
        }
        return result;
    }

    public Task<string?> CacheAsync(string url, string gameId, CancellationToken ct)
        => BackgroundService.CacheBackgroundFileAsync(url, gameId, ct);

    /// <summary>Awaiting keeps the nullability contract of the interface explicit.</summary>
    public async Task<string?> PrepareVideoAsync(string cachedPath, string gameId, string? sourceUrl, CancellationToken ct)
        => await BackgroundService.PreparePlayableVideoAsync(cachedPath, gameId, sourceUrl, ct).ConfigureAwait(false);

    public static bool IsVideoFile(string? path) => BackgroundService.IsVideoFile(path);

    public static IReadOnlyList<string> AvailableGames()
        => GameProfiles.All.Select(x => x.Id).ToArray();
}
