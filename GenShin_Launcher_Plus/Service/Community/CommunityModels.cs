using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

public enum CommunityRegion
{
    China,
    Global,
}

public enum CommunityAuthState
{
    Pending,
    Completed,
    Cancelled,
    Expired,
}

public enum CommunityPageKind
{
    GenshinSpiralAbyss,
    GenshinImaginariumTheater,
    GenshinStygianOnslaught,
    GenshinTravelersDiary,
    StarRailForgottenHall,
    StarRailPureFiction,
    StarRailApocalypticShadow,
    StarRailChallengePeak,
    StarRailSimulatedUniverse,
    StarRailTrailblazeCalendar,
    ZzzShiyuDefense,
    ZzzDeadlyAssault,
    ZzzInterKnotMonthlyReport,
    DailyNote,
}

public enum CommunityQueryType
{
    GenshinPrimogem,
    GenshinCrystal,
    GenshinResin,
    GenshinArtifact,
    GenshinWeapon,
    GenshinBeyondCrystal,
    GenshinBeyondGachaCoin,
    StarRailStellar,
    StarRailDreams,
    StarRailRelic,
    StarRailLightCone,
    StarRailPower,
    ZzzMonochrome,
    ZzzPolychrome,
    ZzzPurchaseGift,
    ZzzBattery,
    ZzzEngine,
    ZzzDisk,
    ZzzBattlePass,
}

public sealed record CommunityLoginSession(
    string Id,
    CommunityRegion Region,
    Uri LoginUri,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    CommunityAuthState State = CommunityAuthState.Pending)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

public sealed record CommunityAccount(
    string Id,
    CommunityRegion Region,
    string Nickname,
    string? AvatarUrl,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastVerified,
    bool HasCredential = true)
{
    public string DisplayName => $"{Nickname} ({Region})";
}

public sealed record CommunityRole(
    string AccountId,
    string GameBiz,
    string Uid,
    string Region,
    string Nickname,
    int Level,
    string RegionName,
    string? HeadIcon = null)
{
    public string Key => $"{AccountId}/{GameBiz}/{Uid}/{Region}";

    public GameBizParts Game => new(GameBiz);
}

public readonly record struct GameBizParts(string Value)
{
    public string Game
    {
        get
        {
            string raw = Value.Contains('_', StringComparison.Ordinal) ? Value[..Value.IndexOf('_')] : Value;
            return raw.ToLowerInvariant() switch
            {
                "hk4e" => "genshin",
                "hkrpg" => "starrail",
                "nap" => "zzz",
                _ => raw,
            };
        }
    }
    public string Server => Value.Contains('_', StringComparison.Ordinal) ? Value[(Value.IndexOf('_') + 1)..] : string.Empty;
}

public sealed record CommunityApiResponse(
    int Retcode,
    string Message,
    JToken Data,
    Uri RequestUri,
    DateTimeOffset ReceivedAt,
    bool FromCache = false,
    string? Warning = null);

public sealed record CommunityRecordItem(
    string Key,
    string Title,
    string Value,
    string Period,
    JObject Raw);

public sealed record CommunityPageResult(
    CommunityPageKind Kind,
    CommunityRole Role,
    string Period,
    IReadOnlyList<CommunityRecordItem> Items,
    JToken Data,
    DateTimeOffset UpdatedAt,
    bool FromCache,
    string? Warning = null)
{
    public bool HasData => Items.Count > 0 || Data.Type != JTokenType.Null;
}

public sealed record CommunityDailyNote(
    CommunityRole Role,
    int CurrentResin,
    int MaxResin,
    int ResinRecoverySeconds,
    int DailyTaskFinished,
    int DailyTaskTotal,
    int ExpeditionFinished,
    int ExpeditionTotal,
    bool PrivacyDisabled,
    DateTimeOffset UpdatedAt,
    bool FromCache,
    string? Warning = null)
{
    public TimeSpan ResinRecovery => TimeSpan.FromSeconds(Math.Max(0, ResinRecoverySeconds));
    public bool IsResinFull => MaxResin > 0 && CurrentResin >= MaxResin;
}

public sealed record CommunityQueryItem(
    long Id,
    CommunityQueryType Type,
    string Action,
    long Amount,
    DateTimeOffset? Time,
    string Name,
    JObject Raw);

public sealed record CommunityQueryResult(
    CommunityQueryType Type,
    string GameBiz,
    long Uid,
    IReadOnlyList<CommunityQueryItem> Items,
    bool HasMore,
    long? NextEndId,
    long AddedTotal,
    long ConsumedTotal,
    DateTimeOffset UpdatedAt);

public sealed record CommunitySelfQuerySession(
    string Id,
    string GameBiz,
    CommunityRegion Region,
    Uri SafeUri,
    DateTimeOffset ExpiresAt);

public sealed record CommunityQueryUserInfo(
    string GameBiz,
    long Uid,
    string Nickname,
    string Region,
    string? AvatarUrl);

public sealed record CommunityGachaSyncResult(
    CommunityRole Role,
    IReadOnlyList<GenShin_Launcher_Plus.Service.Library.GachaRow> Rows,
    int Added,
    bool StoppedAtExistingRecord);

public sealed record GameAuthCredential(string Stoken, string Mid, long? Aid = null);

public sealed record GameAuthTicket(
    string GameBiz,
    string Ticket,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    public string BuildLaunchArgument(DateTimeOffset now)
    {
        if (IsExpired(now)) throw new InvalidOperationException("The game login ticket has expired.");
        if (string.IsNullOrWhiteSpace(Ticket)) throw new InvalidOperationException("The game login ticket is empty.");
        return "login_auth_ticket=" + Ticket;
    }
}

public class CommunityApiException : Exception
{
    public int Retcode { get; }
    public CommunityApiException(int retcode, string message) : base($"Community API returned {retcode}: {message}")
        => Retcode = retcode;
}

public sealed class CommunityCredentialExpiredException : CommunityApiException
{
    public CommunityCredentialExpiredException(int retcode, string message) : base(retcode, message) { }
}

public sealed class CommunityRateLimitException : CommunityApiException
{
    public CommunityRateLimitException(int retcode, string message) : base(retcode, message) { }
}

internal static class CommunityPageKindExtensions
{
    public static string Title(this CommunityPageKind kind) => kind switch
    {
        CommunityPageKind.GenshinSpiralAbyss => "原神 · 深境螺旋",
        CommunityPageKind.GenshinImaginariumTheater => "原神 · 幻想真境剧诗",
        CommunityPageKind.GenshinStygianOnslaught => "原神 · 幽境危战",
        CommunityPageKind.GenshinTravelersDiary => "原神 · 旅行札记",
        CommunityPageKind.StarRailForgottenHall => "星铁 · 忘却之庭",
        CommunityPageKind.StarRailPureFiction => "星铁 · 虚构叙事",
        CommunityPageKind.StarRailApocalypticShadow => "星铁 · 末日幻影",
        CommunityPageKind.StarRailChallengePeak => "星铁 · 异相仲裁",
        CommunityPageKind.StarRailSimulatedUniverse => "星铁 · 模拟宇宙",
        CommunityPageKind.StarRailTrailblazeCalendar => "星铁 · 开拓月历",
        CommunityPageKind.ZzzShiyuDefense => "绝区零 · 式舆防卫战",
        CommunityPageKind.ZzzDeadlyAssault => "绝区零 · 危局强袭",
        CommunityPageKind.ZzzInterKnotMonthlyReport => "绝区零 · 绳网月报",
        CommunityPageKind.DailyNote => "实时便笺",
        _ => kind.ToString(),
    };

    public static string RequiredGame(this CommunityPageKind kind) => kind switch
    {
        CommunityPageKind.GenshinSpiralAbyss or CommunityPageKind.GenshinImaginariumTheater or
        CommunityPageKind.GenshinStygianOnslaught or CommunityPageKind.GenshinTravelersDiary => "genshin",
        CommunityPageKind.StarRailForgottenHall or CommunityPageKind.StarRailPureFiction or
        CommunityPageKind.StarRailApocalypticShadow or CommunityPageKind.StarRailChallengePeak or
        CommunityPageKind.StarRailSimulatedUniverse or CommunityPageKind.StarRailTrailblazeCalendar => "starrail",
        CommunityPageKind.ZzzShiyuDefense or CommunityPageKind.ZzzDeadlyAssault or
        CommunityPageKind.ZzzInterKnotMonthlyReport => "zzz",
        CommunityPageKind.DailyNote => string.Empty,
        _ => string.Empty,
    };
}
