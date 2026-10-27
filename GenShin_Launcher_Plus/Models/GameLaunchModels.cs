using System;
using System.Collections.Generic;

namespace GenShin_Launcher_Plus.Models;

public enum GameLaunchMode
{
    Direct,
    ThirdPartyTool,
    CommandShell,
}

public enum GameLaunchStatus
{
    Started,
    AlreadyRunning,
    Cancelled,
    NotInstalled,
    InvalidConfiguration,
    Failed,
}

public sealed record GameLaunchRequest(
    GameBiz GameBiz,
    string InstallPath,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    GameLaunchMode Mode,
    string? ThirdPartyToolPath = null,
    bool UseRunAs = true);

public sealed class GameLaunchResult
{
    public GameLaunchStatus Status { get; init; }
    public string? ErrorMessage { get; init; }
    public int? LauncherProcessId { get; init; }
    public int? GameProcessId { get; init; }
    public bool IsSuccess => Status is GameLaunchStatus.Started or GameLaunchStatus.AlreadyRunning;

    public static GameLaunchResult Started(int? launcherProcessId = null, int? gameProcessId = null)
        => new() { Status = GameLaunchStatus.Started, LauncherProcessId = launcherProcessId, GameProcessId = gameProcessId };

    public static GameLaunchResult Failure(GameLaunchStatus status, string message)
        => new() { Status = status, ErrorMessage = message };
}

public sealed record GameResolutionSetting(int Width, int Height, bool IsFullScreen);

[Flags]
public enum GameSettingCapability
{
    None = 0,
    Resolution = 1,
    Fps = 2,
    VoiceLanguage = 4,
    GenshinHdr = 8,
}

public sealed record GameSettingsSnapshot(
    GameSettingCapability Capabilities,
    GameResolutionSetting? Resolution,
    int? Fps,
    int? VoiceLanguage,
    GenshinHdrSettings? Hdr);

public sealed record GenshinHdrSettings(bool Enabled, int MaxLuminance, int SceneLuminance, int UiLuminance);

public sealed record GameAvailabilityInfo(
    string GameBiz,
    string DisplayStatus,
    string? ReservationLink,
    string? Introduction,
    bool IsAvailable,
    bool IsComingSoon,
    bool IsReservationEnabled)
{
    public static GameAvailabilityInfo Available(string gameBiz)
        => new(gameBiz, "LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE", null, null, true, false, false);
}

public sealed record GameNoticeLaunchInfo(string GameBiz, string Url, string Uid);

