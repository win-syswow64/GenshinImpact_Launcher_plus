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
            return Models.GameProfiles.FindChannel(Value)?.Biz.Game ?? Models.GameProfiles.FindByServiceId(raw)?.Id ?? raw;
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
    private static readonly Dictionary<CommunityPageKind, Games.Features.CommunityPageProfile> Pages = Models.GameProfiles.All
        .SelectMany(profile => profile.Community?.Pages ?? []).DistinctBy(page => page.Kind).ToDictionary(page => page.Kind);

    public static string Title(this CommunityPageKind kind) => Pages.GetValueOrDefault(kind)?.Title ?? kind.ToString();
    public static bool IsMonthly(this CommunityPageKind kind) => Pages.GetValueOrDefault(kind)?.IsMonthly == true;
}
