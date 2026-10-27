using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GenShin_Launcher_Plus.Models;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Per-game registry settings adapter.  Each writer changes only the known
/// value and keeps all unknown JSON fields intact, matching Starward's
/// game-specific setting behavior without replacing a whole registry object.
/// </summary>
public sealed class GameSettingsService
{
    private const string GeneralData = "GENERAL_DATA_h2389025596";
    private const string GeneralDataV2Screen = "GENERAL_DATA_V2_ScreenSettingData_h1916288658";
    private const string GraphicsModel = "GraphicsSettings_Model_h2986158309";
    private const string GraphicsQuality = "GraphicsSettings_GraphicsQuality_h523255858";
    private const string PcResolution = "GraphicsSettings_PCResolution_h431323223";
    private const string FullscreenGenshin = "Screenmanager Is Fullscreen mode_h3981298716";
    private const string FullscreenZzz = "Screenmanager Fullscreen mode_h3630240806";
    private const string ResolutionWidth = "Screenmanager Resolution Width_h182942802";
    private const string ResolutionHeight = "Screenmanager Resolution Height_h2627697771";
    private const string LocalAudioLanguage = "LanguageSettings_LocalAudioLanguage_h882585060";
    private const string WindowsHdr = "WINDOWS_HDR_ON_h3132281285";

    public GameSettingsSnapshot Read(GameBiz biz)
    {
        var capabilities = GetCapabilities(biz);
        return new GameSettingsSnapshot(
            capabilities,
            ReadResolution(biz),
            ReadFps(biz),
            ReadVoiceLanguage(biz),
            biz.Game == "genshin" ? ReadGenshinHdr(biz) : null);
    }

    public string ReadGraphicsPreset(GameBiz biz)
    {
        try
        {
            int quality = ReadDword(GetKey(biz), GraphicsQuality);
            return quality switch
            {
                1 => "low",
                2 => "medium",
                3 => "high",
                4 => "very-high",
                _ => "custom",
            };
        }
        catch { return "custom"; }
    }

    public bool TryWriteGraphicsPreset(GameBiz biz, string preset, out string? error)
    {
        int quality = preset switch
        {
            "low" => 1,
            "medium" => 2,
            "high" => 3,
            "very-high" => 4,
            "custom" => 0,
            _ => -1,
        };
        if (quality < 0)
        {
            error = "画质预设无效。";
            return false;
        }
        try
        {
            using var key = GetKey(biz);
            key.SetValue(GraphicsQuality, quality, RegistryValueKind.DWord);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入画质预设失败：{ex.Message}";
            return false;
        }
    }

    public static GameSettingCapability GetCapabilities(GameBiz biz)
        => biz.Game switch
        {
            "genshin" => GameSettingCapability.Resolution | GameSettingCapability.VoiceLanguage | GameSettingCapability.GenshinHdr,
            "starrail" => GameSettingCapability.Resolution | GameSettingCapability.Fps | GameSettingCapability.VoiceLanguage,
            "zzz" => GameSettingCapability.Resolution,
            "honkai3" => GameSettingCapability.Resolution,
            _ => GameSettingCapability.None,
        };

    public bool TryWriteResolution(GameBiz biz, GameResolutionSetting setting, out string? error)
    {
        if (!ValidateResolution(setting, out error)) return false;
        try
        {
            var key = GetKey(biz);
            switch (biz.Game)
            {
                case "genshin":
                    key.SetValue(FullscreenGenshin, setting.IsFullScreen ? 1 : 0, RegistryValueKind.DWord);
                    SetDword(key, ResolutionWidth, setting.Width);
                    SetDword(key, ResolutionHeight, setting.Height);
                    break;
                case "zzz":
                    key.SetValue(FullscreenZzz, setting.IsFullScreen ? 1 : 3, RegistryValueKind.DWord);
                    SetDword(key, ResolutionWidth, setting.Width);
                    SetDword(key, ResolutionHeight, setting.Height);
                    break;
                case "starrail":
                    if (!TryUpdateRegistryJson(key, PcResolution, node =>
                    {
                        node["width"] = setting.Width;
                        node["height"] = setting.Height;
                        node["isFullScreen"] = setting.IsFullScreen;
                    }, createWhenMissing: true, out error)) return false;
                    key.SetValue(FullscreenZzz, setting.IsFullScreen ? 1 : 3, RegistryValueKind.DWord);
                    SetDword(key, ResolutionWidth, setting.Width);
                    SetDword(key, ResolutionHeight, setting.Height);
                    break;
                case "honkai3":
                    if (!TryUpdateRegistryJson(key, GeneralDataV2Screen, node =>
                    {
                        node["width"] = setting.Width;
                        node["height"] = setting.Height;
                        node["isFullScreen"] = setting.IsFullScreen;
                    }, createWhenMissing: true, out error)) return false;
                    key.SetValue(FullscreenGenshin, setting.IsFullScreen ? 1 : 0, RegistryValueKind.DWord);
                    SetDword(key, ResolutionWidth, setting.Width);
                    SetDword(key, ResolutionHeight, setting.Height);
                    break;
                default:
                    error = "当前游戏不支持图形设置。";
                    return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入游戏图形设置失败：{ex.Message}";
            return false;
        }
    }

    public bool TryWriteVoiceLanguage(GameBiz biz, int language, out string? error)
    {
        if (language is < 0 or > 3)
        {
            error = "语音语言编号无效。";
            return false;
        }
        try
        {
            var key = GetKey(biz);
            if (biz.Game == "genshin")
            {
                if (!TryUpdateRegistryJson(key, GeneralData, node => node["deviceVoiceLanguageType"] = language,
                        createWhenMissing: true, out error)) return false;
            }
            else if (biz.Game == "starrail")
            {
                var value = language switch { 0 => "cn\0", 1 => "en\0", 2 => "jp\0", 3 => "kr\0", _ => "" };
            key.SetValue(LocalAudioLanguage, Encoding.UTF8.GetBytes(value), RegistryValueKind.Binary);
            }
            else
            {
                error = "当前游戏不支持语音语言设置。";
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入语音设置失败：{ex.Message}";
            return false;
        }
    }

    public bool TryWriteFps(GameBiz biz, int fps, out string? error)
    {
        if (biz.Game != "starrail" || fps is not (30 or 60 or 120))
        {
            error = "当前游戏不支持该帧率设置。";
            return false;
        }
        try
        {
            var key = GetKey(biz);
            if (!TryUpdateRegistryJson(key, GraphicsModel, node => node["FPS"] = fps,
                    createWhenMissing: true, out error)) return false;
            // GraphicsQuality=0 is the game's custom preset; otherwise the FPS
            // field is ignored by Star Rail.
            key.SetValue(GraphicsQuality, 0, RegistryValueKind.DWord);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入帧率失败：{ex.Message}";
            return false;
        }
    }

    public GenshinHdrSettings ReadGenshinHdr(GameBiz biz)
    {
        var enabled = false;
        var max = 1000;
        var scene = 300;
        var ui = 350;
        try
        {
            var key = GetKey(biz);
            enabled = Convert.ToInt32(key.GetValue(WindowsHdr, 0) ?? 0) != 0;
            if (ReadJson(key, GeneralData) is { } node)
            {
                max = ReadNumber(node, "maxLuminosity", max);
                scene = ReadNumber(node, "scenePaperWhite", scene);
                ui = ReadNumber(node, "uiPaperWhite", ui);
            }
        }
        catch { }
        return new GenshinHdrSettings(enabled, Math.Clamp(max, 300, 2000), Math.Clamp(scene, 100, 500), Math.Clamp(ui, 150, 550));
    }

    public bool TryWriteGenshinHdr(GameBiz biz, GenshinHdrSettings settings, out string? error)
    {
        if (biz.Game != "genshin")
        {
            error = "只有原神支持该 HDR 设置。";
            return false;
        }
        var value = settings with
        {
            MaxLuminance = Math.Clamp(settings.MaxLuminance, 300, 2000),
            SceneLuminance = Math.Clamp(settings.SceneLuminance, 100, 500),
            UiLuminance = Math.Clamp(settings.UiLuminance, 150, 550),
        };
        try
        {
            var key = GetKey(biz);
            key.SetValue(WindowsHdr, value.Enabled ? 1 : 0, RegistryValueKind.DWord);
            if (!TryUpdateRegistryJson(key, GeneralData, node =>
                {
                    node["maxLuminosity"] = value.MaxLuminance;
                    node["scenePaperWhite"] = value.SceneLuminance;
                    node["uiPaperWhite"] = value.UiLuminance;
                }, createWhenMissing: true, out error)) return false;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入 HDR 设置失败：{ex.Message}";
            return false;
        }
    }

    public bool TryWriteGenshinHdrEnabled(GameBiz biz, bool enabled, out string? error)
    {
        if (biz.Game != "genshin")
        {
            error = "只有原神支持该 HDR 设置。";
            return false;
        }
        try
        {
            using var key = GetKey(biz);
            key.SetValue(WindowsHdr, enabled ? 1 : 0, RegistryValueKind.DWord);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入 HDR 开关失败：{ex.Message}";
            return false;
        }
    }

    public static bool ValidateResolution(GameResolutionSetting setting, out string? error)
    {
        if (setting.Width is < 320 or > 16384 || setting.Height is < 200 or > 8640)
        {
            error = "分辨率必须在 320×200 到 16384×8640 之间。";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Pure helper used by the smoke tests and by registry writers.</summary>
    public static bool TryUpdateJsonField(string? json, string field, JsonNode value, bool createWhenMissing, out string? updated)
    {
        updated = null;
        if (string.IsNullOrWhiteSpace(field)) return false;
        JsonObject node;
        if (string.IsNullOrWhiteSpace(json))
        {
            if (!createWhenMissing) return false;
            node = new JsonObject();
        }
        else
        {
            try { node = JsonNode.Parse(json)?.AsObject() ?? throw new JsonException(); }
            catch { return false; }
        }
        node[field] = value.DeepClone();
        updated = node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        return true;
    }

    private GameResolutionSetting? ReadResolution(GameBiz biz)
    {
        try
        {
            var key = GetKey(biz);
            if (biz.Game is "starrail" or "honkai3")
            {
                var value = ReadJson(key, biz.Game == "starrail" ? PcResolution : GeneralDataV2Screen);
                if (value is not null)
                    return new GameResolutionSetting(ReadInt(value, "width", 0), ReadInt(value, "height", 0),
                        value["isFullScreen"]?.GetValue<bool>() ?? false);
            }
            var width = ReadDword(key, ResolutionWidth);
            var height = ReadDword(key, ResolutionHeight);
            if (width > 0 && height > 0)
            {
                var fullscreenValue = biz.Game == "zzz" ? FullscreenZzz : FullscreenGenshin;
                var fullscreen = ReadDword(key, fullscreenValue) == (biz.Game == "zzz" ? 1 : 1);
                return new GameResolutionSetting(width, height, fullscreen);
            }
        }
        catch { }
        return null;
    }

    private int? ReadFps(GameBiz biz)
    {
        if (biz.Game != "starrail") return null;
        try
        {
            var value = ReadJson(GetKey(biz), GraphicsModel)?["FPS"]?.GetValue<int>();
            return value is 30 or 60 or 120 ? value : 60;
        }
        catch { return 60; }
    }

    private int? ReadVoiceLanguage(GameBiz biz)
    {
        try
        {
            var key = GetKey(biz);
            if (biz.Game == "genshin")
                return ReadJson(key, GeneralData)?["deviceVoiceLanguageType"]?.GetValue<int>();
            if (biz.Game == "starrail")
            {
                var bytes = key.GetValue(LocalAudioLanguage, null) as byte[];
                var value = bytes == null ? "" : Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                return value switch { "cn" => 0, "en" => 1, "jp" => 2, "kr" => 3, _ => null };
            }
        }
        catch { }
        return null;
    }

    private static RegistryKey GetKey(GameBiz biz)
    {
        var profile = GameProfiles.FindById(biz.Game) ?? throw new InvalidOperationException("未知游戏。");
        return Registry.CurrentUser.CreateSubKey(RemoveHivePrefix(profile.GetRegistryKey(biz)), writable: true)
            ?? throw new InvalidOperationException("无法打开游戏注册表项。");
    }

    private static string RemoveHivePrefix(string path)
        => path.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase)
            ? path["HKEY_CURRENT_USER\\".Length..]
            : path;

    private static JsonObject? ReadJson(RegistryKey key, string valueName)
    {
        try
        {
            var bytes = key.GetValue(valueName) as byte[];
            if (bytes is null) return null;
            return JsonNode.Parse(Encoding.UTF8.GetString(bytes).TrimEnd('\0'))?.AsObject();
        }
        catch { return null; }
    }

    private static bool TryUpdateRegistryJson(RegistryKey key, string valueName, Action<JsonObject> update,
        bool createWhenMissing, out string? error)
    {
        var original = key.GetValue(valueName) as byte[];
        var text = original is null ? null : Encoding.UTF8.GetString(original).TrimEnd('\0');
        JsonObject node;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!createWhenMissing)
            {
                error = $"游戏设置 {valueName} 不存在，已拒绝覆盖。";
                return false;
            }
            node = new JsonObject();
        }
        else
        {
            try
            {
                node = JsonNode.Parse(text)?.AsObject() ?? throw new JsonException();
            }
            catch
            {
                error = $"游戏设置 {valueName} 不是有效 JSON，已拒绝覆盖。";
                return false;
            }
        }
        try
        {
            update(node);
            key.SetValue(valueName, Encoding.UTF8.GetBytes(node.ToJsonString() + "\0"), RegistryValueKind.Binary);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"游戏设置 {valueName} 写入失败：{ex.Message}";
            return false;
        }
    }

    private static int ReadDword(RegistryKey key, string name)
        => Convert.ToInt32(key.GetValue(name, 0) ?? 0);

    private static void SetDword(RegistryKey key, string name, int value)
        => key.SetValue(name, value, RegistryValueKind.DWord);

    private static int ReadInt(JsonObject node, string name, int fallback)
    {
        try { return node[name]?.GetValue<int>() ?? fallback; }
        catch { return fallback; }
    }

    private static int ReadNumber(JsonObject node, string name, int fallback)
    {
        try { return (int)Math.Round(node[name]?.GetValue<double>() ?? fallback); }
        catch { return fallback; }
    }
}
