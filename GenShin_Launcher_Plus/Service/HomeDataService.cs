using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

internal sealed record HomeNews(List<GameBannerItem> Banners, List<GameNewsItem> Activity,
    List<GameNewsItem> Announcements, List<GameNewsItem> Information)
{
    public bool HasContent => Banners.Count + Activity.Count + Announcements.Count + Information.Count > 0;
}

internal static class HomeDataService
{
    private static readonly ConcurrentDictionary<string, HomeNews> News = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Latest, string? Predownload)> Releases =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<Task<(string? Latest, string? Predownload)>>> ReleaseRequests =
        new(StringComparer.OrdinalIgnoreCase);

    public static HomeNews? ReadNews(string gameBiz) => News.TryGetValue(gameBiz, out var news) ? news : null;

    public static Task<HomeNews> LoadNewsAsync(string gameBiz,
        Func<string, CancellationToken, Task<GameLauncherContent>> fetch, CancellationToken ct)
        => Task.Run(async () =>
        {
            var content = await fetch(gameBiz, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var news = new HomeNews(content.Banners, Select("活动"), Select("公告"), Select("资讯"));
            if (news.HasContent)
                return News.AddOrUpdate(gameBiz, news, (_, previous) =>
                    ReferenceEquals(previous.Banners, news.Banners) &&
                    previous.Activity.SequenceEqual(news.Activity) &&
                    previous.Announcements.SequenceEqual(news.Announcements) &&
                    previous.Information.SequenceEqual(news.Information) ? previous : news);
            return ReadNews(gameBiz) ?? news;

            List<GameNewsItem> Select(string category)
                => content.News.Where(item => item.Category == category).Take(3).ToList();
        }, ct);

    public static async Task<(string? Latest, string? Predownload)> GetReleaseAsync(string gameBiz, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Releases.TryGetValue(gameBiz, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(2))
            return (cached.Latest, cached.Predownload);
        var request = ReleaseRequests.GetOrAdd(gameBiz,
            key => new Lazy<Task<(string?, string?)>>(() => FetchReleaseAsync(key)));
        return await request.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(string? Latest, string? Predownload)> FetchReleaseAsync(string gameBiz)
    {
        try
        {
            var release = await HoYoPlayApiService.GetLatestVersionsAsync(gameBiz).ConfigureAwait(false);
            if (release.Latest != null) Releases[gameBiz] = (DateTimeOffset.UtcNow, release.Latest, release.Predownload);
            return release.Latest == null && Releases.TryGetValue(gameBiz, out var previous)
                ? (previous.Latest, previous.Predownload) : release;
        }
        finally { ReleaseRequests.TryRemove(gameBiz, out _); }
    }
}
