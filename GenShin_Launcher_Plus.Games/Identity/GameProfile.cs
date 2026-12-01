using GenShin_Launcher_Plus.Games.Features;

namespace GenShin_Launcher_Plus.Models;

/// <summary>游戏的固定配置。运行状态、磁盘和注册表操作由应用中的功能服务负责。</summary>
public sealed class GameProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required GameClientProfile China { get; init; }
    public required GameClientProfile Global { get; init; }
    public required IReadOnlyList<GameChannelProfile> Channels { get; init; }
    public string? BilibiliSdkPath { get; init; }
    public string? ScreenshotDirectory { get; init; }
    public string? VoiceRecordPath { get; init; }
    public GameAccountProfile Account { get; init; } = new();
    public GameSettingsProfile Settings { get; init; } = GameSettingsProfile.Unsupported;
    public GameCommunityProfile? Community { get; init; }
    public GameGachaProfile? Gacha { get; init; }
    public GameNoticeProfile? Notice { get; init; }
    public string IconPath => $"/Images/{Id}_icon.png";
    public string CnExeName => China.Executable;
    public string GlobalExeName => Global.Executable;
    public string CnDataFolder => China.DataFolder;
    public string GlobalDataFolder => Global.DataFolder;
    public string DataRegistryValue => "GENERAL_DATA_h2389025596";

    public string GetExeName(GameBiz biz) => GetClient(biz).Executable;
    public string GetDataFolder(GameBiz biz) => GetClient(biz).DataFolder;
    public string GetInstallDirectory(GameBiz biz) => GetClient(biz).InstallDirectory;
    public string GetSuggestedInstallFolder(GameBiz biz) => GetClient(biz).SuggestedFolder ?? GetInstallDirectory(biz);
    private GameClientProfile GetClient(GameBiz biz) => biz.IsChinaServer() || biz.IsBilibili() ? China : Global;

    public string GetRegistryKey(GameBiz biz) => Channels.FirstOrDefault(channel => channel.Biz == biz)?.RegistryKey
        ?? GetClient(biz).RegistryKey;

    public string GetSdkRegistryValue(GameBiz biz) => biz.IsChinaServer() || biz.IsBilibili()
        ? "MIHOYOSDK_ADL_PROD_CN_h3123967166" : "MIHOYOSDK_ADL_PROD_OVERSEA_h1158948810";

    public List<GameBiz> GetSupportedServers() => Channels.Select(channel => channel.Biz).ToList();
    public bool SupportsCloud(GameBiz biz) => Channels.Any(channel => channel.Biz == biz && channel.CloudDownloadUrl != null);
}

public sealed record GameClientProfile(string Executable, string DataFolder, string RegistryKey,
    string InstallDirectory, string? SuggestedFolder = null);

/// <summary>具体区服的 HoYoPlay 标识。不同区服可以共用客户端配置，但使用独立的 GameBiz。</summary>
public sealed record GameChannelProfile(GameBiz Biz, string HoYoPlayBiz, string GameId, string LauncherId,
    int Channel = 1, int SubChannel = 1, string? RegistryKey = null, string? CloudDownloadUrl = null)
{
    public static GameChannelProfile China(GameBiz biz, string serviceBiz, string gameId, string? cloudDownloadUrl = null)
        => new(biz, serviceBiz, gameId, "jGHBHlcOq1", CloudDownloadUrl: cloudDownloadUrl);

    public static GameChannelProfile Global(GameBiz biz, string serviceBiz, string gameId, string? registryKey = null, string? cloudDownloadUrl = null)
        => new(biz, serviceBiz, gameId, "VYTpXlbWo8", RegistryKey: registryKey, CloudDownloadUrl: cloudDownloadUrl);

    public static GameChannelProfile Bilibili(GameBiz biz, string serviceBiz, string gameId, string launcherId)
        => new(biz, serviceBiz, gameId, launcherId, 14, 0);
}
