using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Library;

public static class GachaCacheReader
{
    public static async Task<string> FindAsync(GameBiz biz, string installPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var profile = GameProfiles.FindById(biz.Game);
        if (profile?.Gacha == null) throw new NotSupportedException("当前游戏不支持从缓存读取抽卡链接。");
        string folder = profile.GetDataFolder(biz);
        if (string.IsNullOrWhiteSpace(installPath) || !Path.IsPathFullyQualified(installPath))
            throw new InvalidDataException("请先设置当前区服的安装路径。");
        string root = Path.Combine(installPath, folder, "webCaches");
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("找不到游戏网页缓存，请先在游戏中打开抽卡记录页面。");
        var candidates = new List<string> { Path.Combine(root, "Cache", "Cache_Data", "data_2") };
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                candidates.Add(Path.Combine(dir, "Cache", "Cache_Data", "data_2"));
        }
        foreach (string file in candidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 65536);
            char[] buffer = new char[65536];
            string carry = "";
            string? latest = null;
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                string text = carry + new string(buffer, 0, read);
                foreach (Match match in Regex.Matches(text, "https://[^\\x00-\\x20\\\"<>]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                {
                    if (match.Index + match.Length == text.Length && !reader.EndOfStream) continue;
                    try
                    {
                        GachaSyncService.ParseAuthorization(match.Value, biz);
                        if (!IsRecordPage(new Uri(match.Value), biz)) continue;
                        latest = match.Value;
                    }
                    catch (InvalidDataException) { }
                }
                carry = text.Length > 32768 ? text[^32768..] : text;
            }
            if (latest != null) return latest;
        }
        throw new InvalidDataException("没有找到有效记录链接，请在游戏中重新打开记录页面后再试。");
    }

    private static bool IsRecordPage(Uri uri, GameBiz biz)
    {
        var profile = GachaSyncService.GetProfile(biz);
        var endpoint = new Uri(profile.GetEndpoint(biz));
        if (uri.Host == endpoint.Host)
            return uri.AbsolutePath == endpoint.AbsolutePath ||
                (profile.SpecialPoolTypes is { Count: > 0 } special && uri.AbsolutePath == new Uri(profile.GetEndpoint(biz, special[0])).AbsolutePath);
        string prefix = profile.GetCachePath(biz);
        // 同域名和 authkey 的活动页也可能出现在缓存中，必须匹配真实抽卡记录路径。
        string path = uri.AbsolutePath;
        return prefix.Length > 0 && (path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal) ||
            path == prefix + "-v2" || path.StartsWith(prefix + "-v2/", StringComparison.Ordinal));
    }
}
