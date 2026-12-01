using System;
using System.Collections.Generic;
using System.IO;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

internal static class VoicePackageRecords
{
    internal static string? GetRelativePath(string? gameBiz, GameLaunchConfig? config)
    {
        if (!string.IsNullOrWhiteSpace(config?.AudioPackageScanFile))
            return config.AudioPackageScanFile;
        if (string.IsNullOrWhiteSpace(gameBiz)) return null;

        // HoYoPlay publishes these paths for the supported channels. Keep
        // local recognition and completion tracking available offline.
        var biz = new GameBiz(HoYoPlayGameMap.ToAppBiz(gameBiz));
        if (!biz.IsKnown()) return null;
        return biz.Game switch
        {
            "genshin" => $"{GameProfiles.Genshin.GetDataFolder(biz)}/Persistent/audio_lang_14",
            "starrail" => "StarRail_Data/Persistent/AudioLaucherRecord.txt",
            "zzz" => "ZenlessZoneZero_Data/Persistent/audio_lang_launcher",
            "petitplanet" => "PetitPlanet_Data/Persistent/audio_lang",
            _ => null,
        };
    }

    // A readable empty record is authoritative. Null allows older installs
    // without a usable record to fall back to resource-based detection.
    internal static HashSet<string>? ReadInstalledLanguages(string installPath, string? gameBiz, GameLaunchConfig? config = null)
    {
        var relativePath = GetRelativePath(gameBiz, config);
        if (relativePath == null) return null;
        var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, relativePath);
        if (path == null || !File.Exists(path) || !CrossServerReuseService.IsSafePath(installPath, path)) return null;

        try
        {
            var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadLines(path))
            {
                if (NormalizeField(line) is { } field) languages.Add(field);
            }
            return languages;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug($"无法读取已安装语音记录：{ex.Message}", "Sophon");
            return null;
        }
    }

    internal static string? NormalizeField(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return normalized switch
        {
            "zh-cn" or "zh_cn" or "chinese" or "chinese(prc)" => "zh-cn",
            "en-us" or "en_us" or "english" or "english(us)" => "en-us",
            "ja-jp" or "ja_jp" or "japanese" => "ja-jp",
            "ko-kr" or "ko_kr" or "korean" => "ko-kr",
            _ => HoYoPlayApiService.GetAudioManifestLanguage(normalized),
        };
    }
}
