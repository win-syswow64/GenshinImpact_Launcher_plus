using System;
using System.Collections.Generic;
using System.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

public sealed record GachaDeleteFilter(
    string? Game = null,
    string? Uid = null,
    DateTimeOffset? FromInclusive = null,
    DateTimeOffset? ToInclusive = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Game) && string.IsNullOrWhiteSpace(Uid))
            throw new ArgumentException("Deleting gacha records requires a game or account UID.");
        if (FromInclusive.HasValue && ToInclusive.HasValue && FromInclusive > ToInclusive)
            throw new ArgumentException("The deletion start time must not be after the end time.");
    }
}

public sealed record GachaDeletePreview(
    int Count,
    IReadOnlyDictionary<string, int> ByAccount,
    DateTimeOffset? Earliest,
    DateTimeOffset? Latest);

public sealed record GachaImportPreview(
    string Format,
    string Game,
    string Uid,
    int Count,
    IReadOnlyList<string> Warnings);

public sealed record GachaSyncOptions(
    bool FullSync = true,
    string? AccountUid = null,
    string? Language = null,
    int MaxPagesPerPool = 10_000,
    int RequestDelayMilliseconds = 300,
    IReadOnlyCollection<GachaRow>? ExistingRows = null);

public sealed record GachaSyncResult(
    IReadOnlyList<GachaRow> Fetched,
    int Added,
    string AccountUid,
    bool Incremental,
    bool StoppedAtExistingRecord);

public sealed record GachaItemMetadata(
    string Game,
    string ItemId,
    string Language,
    string Name,
    string? ItemType = null,
    int? Rank = null,
    string? Icon = null);

public sealed record GachaMetadataUpdateResult(
    string Game,
    string Language,
    int Count,
    bool UsedCache,
    DateTimeOffset UpdatedAt);

public sealed record GachaPoolHistory(
    string Game,
    string Pool,
    string Name,
    DateTimeOffset? Start = null,
    DateTimeOffset? End = null,
    IReadOnlyCollection<string>? UpItemIds = null);

public sealed record GachaPoolStatistics(
    string Game,
    string Uid,
    string Pool,
    string PoolName,
    int Count,
    int HighestRankCount,
    int SinceLastHighest,
    int UpCount,
    int NonUpCount,
    int UnknownUpCount,
    bool MissingHistory,
    DateTimeOffset? Start,
    DateTimeOffset? End);

public sealed record BeyondGachaStatistics(
    string Uid,
    string Pool,
    int Count,
    int HighestRankCount,
    int SinceLastHighest,
    int UpCount,
    int NonUpCount,
    int UnknownUpCount,
    DateTimeOffset? Start,
    DateTimeOffset? End);

public enum PlayTimeChartRange
{
    Days,
    Weeks,
    Months,
    Years,
    All,
    Banners,
    Versions,
}

public enum PlayTimeEventState
{
    Start,
    Play,
    Stop,
    Error,
}

public sealed record PlayTimeEvent(
    string GameBiz,
    int ProcessId,
    DateTimeOffset Time,
    PlayTimeEventState State);

public sealed record PlayTimeInterval(
    string GameBiz,
    int ProcessId,
    DateTimeOffset Started,
    DateTimeOffset Ended,
    bool Interrupted = false)
{
    public TimeSpan Duration => Ended > Started ? Ended - Started : TimeSpan.Zero;
}

public sealed record PlayTimeDailyStat(DateOnly Date, TimeSpan Duration, int SessionCount)
{
    public double Minutes => Math.Max(0, Duration.TotalMinutes);
}

public sealed record PlayTimeChartPoint(
    string Label,
    DateOnly Start,
    DateOnly End,
    TimeSpan Duration)
{
    public double Minutes => Math.Max(0, Duration.TotalMinutes);
}

public sealed record PlayTimeMetrics(
    TimeSpan Total,
    TimeSpan Today,
    TimeSpan LastSevenDays,
    TimeSpan AverageActiveDay,
    DateOnly? MaxDay,
    TimeSpan MaxDayDuration,
    TimeSpan LongestSession,
    PlayTimeInterval? RecentSession,
    int SessionCount,
    IReadOnlyList<PlayTimeDailyStat> Daily);

public static class GachaGameIds
{
    public static string FromLauncherGame(string game) => game switch
    {
        "genshin" => "hk4e",
        "starrail" => "hkrpg",
        "zzz" => "nap",
        _ => throw new NotSupportedException($"Gacha archive is not supported for {game}.")
    };

    public static bool IsSupported(string game) => game is "hk4e" or "hkrpg" or "nap" or "hk4e_ugc";
}
