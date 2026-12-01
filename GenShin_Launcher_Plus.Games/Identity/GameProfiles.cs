using GenShin_Launcher_Plus.Games;

namespace GenShin_Launcher_Plus.Models;

/// <summary>游戏和区服索引。新增游戏时在 Games 下声明配置并在此登记。</summary>
public static class GameProfiles
{
    public static GameProfile Genshin { get; } = GenshinGame.Create();
    public static GameProfile StarRail { get; } = StarRailGame.Create();
    public static GameProfile ZZZ { get; } = ZenlessGame.Create();
    public static GameProfile Honkai3 { get; } = Honkai3Game.Create();
    public static GameProfile PetitPlanet { get; } = PetitPlanetGame.Create();

    public static IReadOnlyList<GameProfile> All { get; } = Array.AsReadOnly(new[] { Genshin, StarRail, ZZZ, Honkai3, PetitPlanet });
    private static readonly Dictionary<string, GameProfile> Profiles = All.ToDictionary(profile => profile.Id, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, GameChannelProfile> Channels = All.SelectMany(profile => profile.Channels)
        .ToDictionary(channel => channel.Biz.Value, StringComparer.Ordinal);

    // 崩坏3的国际服地区共用 bh3_global 别名。外部别名始终解析到默认国际服。
    private static readonly Dictionary<string, GameChannelProfile> ChannelAliases = Channels.Values
        .GroupBy(channel => channel.HoYoPlayBiz, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.FirstOrDefault(channel => channel.Biz.Server == "global") ?? group.First(),
            StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, GameChannelProfile> CaseInsensitiveChannels = new(Channels, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, GameProfile> ServiceProfiles = All.ToDictionary(
        profile => new GameBiz(profile.Channels[0].HoYoPlayBiz).Game, StringComparer.OrdinalIgnoreCase);
    public static IReadOnlyCollection<string> AllGameBiz => Channels.Keys;

    public static GameProfile? FindById(string id) => Profiles.GetValueOrDefault(id);
    public static GameProfile? FindByServiceId(string id) => ServiceProfiles.GetValueOrDefault(id);
    public static bool ContainsChannel(string biz) => Channels.ContainsKey(biz);
    public static GameChannelProfile? FindChannel(string biz) => CaseInsensitiveChannels.GetValueOrDefault(biz) ?? ChannelAliases.GetValueOrDefault(biz);

    public static int IndexOf(string id)
    {
        for (var index = 0; index < All.Count; index++)
            if (All[index].Id == id) return index;
        return -1;
    }
}
