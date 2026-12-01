namespace GenShin_Launcher_Plus.Games.Features;

public enum GameVoiceSetting { None, GeneralData, UnityLanguageCode }

/// <summary>声明 Windows 游戏设置的读写格式。注册表操作统一由设置服务处理。</summary>
public sealed record GameSettingsProfile(string? FullscreenValue, int WindowedValue = 0, string? ResolutionJsonValue = null,
    GameVoiceSetting VoiceSetting = GameVoiceSetting.None, bool SupportsFps = false, bool SupportsHdr = false)
{
    public static GameSettingsProfile Unsupported { get; } = new(FullscreenValue: null);
    internal const string UnityFullscreen = "Screenmanager Is Fullscreen mode_h3981298716";
    internal const string UnityFullscreenAlternate = "Screenmanager Fullscreen mode_h3630240806";
}
