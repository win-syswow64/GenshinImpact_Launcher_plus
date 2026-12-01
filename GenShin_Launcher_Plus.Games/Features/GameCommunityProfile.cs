using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Games.Features;

/// <summary>社区功能由游戏注册。相同页面类别可以使用各游戏独立的接口、参数和域名。</summary>
public sealed record GameCommunityProfile(IReadOnlyList<CommunityPageProfile> Pages, GameSelfQueryProfile SelfQuery,
    bool UsesChinaPassportRoleLookup = false, string? GachaApiPath = null);

public sealed record CommunityPageProfile(CommunityPageKind Kind, string Title, Func<CommunityRequest, string> BuildUrl, bool IsMonthly = false);

public sealed record CommunityRequest(bool IsGlobal, string Region, string PlayerUid, string Period)
{
    public const string ChinaHost = "api-takumi-record.mihoyo.com";
    public const string GlobalHost = "sg-act-public-api.hoyolab.com";
    public const string GlobalGenshinLedgerHost = "sg-hk4e-api.hoyolab.com";
    public string RecordHost => IsGlobal ? GlobalHost : ChinaHost;
    public string RecordBase => $"https://{RecordHost}{(IsGlobal ? "/event" : "")}/game_record/app";
    public string LedgerHost => IsGlobal ? GlobalHost : "api-takumi.mihoyo.com";
    public string Server => Uri.EscapeDataString(Region);
    public string Uid => Uri.EscapeDataString(PlayerUid);
    public string Schedule => string.IsNullOrWhiteSpace(Period) ? "1" : Month;
    public string Month => Uri.EscapeDataString(Period);
    public string RoleQuery => $"server={Server}&role_id={Uid}";
}
