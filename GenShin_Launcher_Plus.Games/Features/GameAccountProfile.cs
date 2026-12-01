namespace GenShin_Launcher_Plus.Games.Features;

public enum GameUidSource { None, RegistryText, RegistryNumber, LocalGameLog }

/// <summary>区分 Unity 注册表文本、数值和本地日志三种 UID 存储方式。</summary>
public sealed record GameAccountProfile(GameUidSource UidSource = GameUidSource.None, string? UidRegistryValue = null,
    bool SupportsChinaLaunchTicket = false);
