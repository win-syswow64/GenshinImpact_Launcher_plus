using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

internal static class ZenlessLocalAccount
{
    private const string Record = "PreLoadSWURL:";
    private const int MaxLogs = 8;
    private const int MaxCharsPerLog = 1024 * 1024;

    internal static string? ReadLastGameUid(string? installPath, GameBiz biz, DateTime afterUtc = default)
    {
        if (string.IsNullOrWhiteSpace(installPath) || biz.Game != "zzz" || !biz.IsKnown()) return null;
        try
        {
            var data = Path.Combine(installPath, GameProfiles.ZZZ.GetDataFolder(biz), "Persistent");
            var logPath = Path.Combine(data, "LogDir");
            var storage = Path.Combine(data, "LocalStorage");
            if (!Directory.Exists(logPath) || !Directory.Exists(storage) ||
                !CrossServerReuseService.IsSafePath(installPath, logPath) ||
                !CrossServerReuseService.IsSafePath(installPath, storage))
                return null;

            var logs = new DirectoryInfo(logPath).EnumerateFiles("NAP_*.log")
                .Where(log => log.LastWriteTimeUtc > afterUtc && (log.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(log => log.LastWriteTimeUtc).Take(MaxLogs);
            foreach (var log in logs)
            {
                using var stream = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string? latest = null;
                for (var chars = 0; chars < MaxCharsPerLog && reader.ReadLine() is { } line; chars += line.Length + 1)
                {
                    if (ParseGameUid(line, biz) is { } uid) latest = uid;
                }
                if (latest == null) continue;

                // The launcher webview also logs device IDs elsewhere. Confirm
                // this role has a nonempty per-user game save before using it.
                var save = new FileInfo(Path.Combine(storage, $"USD_{latest}.bin"));
                return save.Exists && save.Length > 0 && CrossServerReuseService.IsSafePath(installPath, save.FullName)
                    ? latest : null;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    internal static string? ParseGameUid(string line, GameBiz biz)
    {
        if (biz.Game != "zzz" || !biz.IsKnown()) return null;
        int index = line.IndexOf(Record, StringComparison.Ordinal);
        if (index < 0) return null;
        var text = line[(index + Record.Length)..].Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/sw.html" ||
            uri.Host != (biz.IsGlobalServer() ? "sdk.hoyoverse.com" : "sdk.mihoyo.com"))
            return null;

        var fields = HttpUtility.ParseQueryString(uri.Query);
        var target = biz.IsGlobalServer() ? "nap_global" : "nap_cn";
        if (fields["game"] != "nap" || fields["gameBiz"] != target) return null;
        if (!biz.IsGlobalServer() && (fields["channel_id"] == "14") != biz.IsBilibili()) return null;
        return NormalizeUid(fields["uid"]);
    }

    internal static string? NormalizeUid(string? uid)
        => uid is { Length: > 0 } && uid.All(char.IsAsciiDigit) &&
            long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value.ToString(CultureInfo.InvariantCulture) : null;
}
