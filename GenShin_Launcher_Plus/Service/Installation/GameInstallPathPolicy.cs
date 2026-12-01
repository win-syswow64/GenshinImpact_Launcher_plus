using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

public static class GameInstallPathPolicy
{
    public static bool TryNormalize(string path, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(path)) { error = "安装目录不能为空。"; return false; }
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrWhiteSpace(root)) { error = "安装目录没有有效磁盘根。"; return false; }
            if (string.Equals(normalized, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            { error = "不能将磁盘根目录作为游戏安装目录。"; return false; }
            if (File.Exists(normalized)) { error = "安装目录已被同名文件占用。"; return false; }
            return true;
        }
        catch (Exception ex) { error = $"安装目录无效：{ex.Message}"; return false; }
    }

    public static bool Validate(string path, IEnumerable<string?> otherPaths, out string? error)
    {
        if (!TryNormalize(path, out var normalized, out error)) return false;
        foreach (var other in otherPaths.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            if (!TryNormalize(other!, out var otherNormalized, out _)) continue;
            if (SameOrNested(normalized, otherNormalized))
            {
                error = "安装目录与其他区服目录重叠。请使用独立目录，资源复用会通过硬链接完成。";
                return false;
            }
        }
        return true;
    }

    public static bool SameOrNested(string left, string right)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
