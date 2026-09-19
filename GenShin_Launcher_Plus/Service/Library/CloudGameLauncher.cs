using System;
using System.Diagnostics;
using System.IO;
using GenShin_Launcher_Plus.Models;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.Service.Library;

public static class CloudGameLauncher
{
    public static bool IsSupported(GameBiz biz) => biz.Value is "genshin_cn" or "genshin_global" or "zzz_cn";

    public static string GetDownloadUrl(GameBiz biz) => biz.Value switch
    {
        "genshin_cn" => "https://ys.mihoyo.com/cloud/#/download",
        "genshin_global" => "https://cloudgenshin.hoyoverse.com/",
        "zzz_cn" => "https://zzz.mihoyo.com/cloud-feat/",
        _ => throw new NotSupportedException("当前区服没有可用的云游戏入口。")
    };

    public static string? FindExecutable(GameBiz biz)
    {
        if (!IsSupported(biz)) return null;
        if (biz.Value == "genshin_global")
        {
            const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Genshin Impact Cloud";
            var folder = (Registry.GetValue(key, "InstallPath", null) as string)?.Trim('"');
            var exe = (Registry.GetValue(key, "ExeName", null) as string)?.Trim('"');
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(exe)) return null;
            return ExistingExecutable(Path.Combine(folder, exe));
        }
        string subkey = biz.Value == "genshin_cn" ? "GenshinImpactCloudGame" : "ZenlessZoneZeroCloud";
        var icon = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\" + subkey, "DisplayIcon", null) as string;
        return ParseDisplayIcon(icon);
    }

    internal static string? ParseDisplayIcon(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string path = value.Trim();
        if (path.StartsWith('"'))
        {
            int end = path.IndexOf('"', 1);
            if (end < 0) return null;
            path = path[1..end];
        }
        else
        {
            int comma = path.LastIndexOf(',');
            if (comma > 0 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma];
        }
        return ExistingExecutable(path);
    }

    private static string? ExistingExecutable(string path) => Path.IsPathFullyQualified(path) &&
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;

    public static Process Start(GameBiz biz)
    {
        string path = FindExecutable(biz) ?? throw new FileNotFoundException("未检测到云游戏客户端，请先从官网下载并安装。");
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (process)
                if (process.SessionId == current.SessionId) throw new InvalidOperationException("云游戏客户端已经运行。");
        }
        return Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) })
            ?? throw new InvalidOperationException("云游戏客户端未能启动。");
    }
}
