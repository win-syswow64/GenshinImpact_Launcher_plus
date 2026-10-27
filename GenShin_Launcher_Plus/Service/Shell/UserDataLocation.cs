using System;
using System.IO;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Shell;

public sealed record UserDataLocationRecord(string Root, DateTimeOffset UpdatedAt);

/// <summary>
/// Resolves where the launcher keeps user data. The default root sits next to
/// the executable; a small pointer file lets the user relocate the data to
/// another drive without every consumer having to change, and without the
/// relocation being able to lose data: the pointer is written only after the
/// migration is verified.
/// </summary>
public static class UserDataLocation
{
    public const string PointerFileName = "UserDataLocation.json";

    public static string ConfigRoot => Path.Combine(AppContext.BaseDirectory, "Config");
    public static string PointerPath => Path.Combine(ConfigRoot, PointerFileName);
    public static string DefaultRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "UserData"));

    public static string Resolve() => Resolve(DefaultRoot, PointerPath, out _);

    public static string Resolve(out string? warning) => Resolve(DefaultRoot, PointerPath, out warning);

    /// <summary>Effective root: the pointer's valid root, otherwise the default root.</summary>
    public static string Resolve(string defaultRoot, string pointerPath, out string? warning)
    {
        string fallback = Normalize(defaultRoot) ?? DefaultRoot;
        TryReadPointer(pointerPath, out string? root, out string? error);
        warning = error;
        if (root is null) return fallback;
        return Normalize(root) ?? fallback;
    }

    public static bool TryReadPointer(string pointerPath, out string? root, out string? error)
    {
        root = null;
        error = null;
        try
        {
            if (!File.Exists(pointerPath)) return true;
            var record = JsonConvert.DeserializeObject<UserDataLocationRecord>(AtomicJsonFile.Read(pointerPath));
            if (record is null || string.IsNullOrWhiteSpace(record.Root))
            {
                error = "用户数据位置记录为空，已使用默认目录。";
                return true;
            }
            if (Normalize(record.Root) is null)
            {
                error = "用户数据位置记录无效，已使用默认目录。";
                return true;
            }
            root = record.Root;
            return true;
        }
        catch (Exception ex)
        {
            error = $"无法读取用户数据位置：{ex.Message}";
            return false;
        }
    }

    public static void WritePointer(string pointerPath, string root)
    {
        string normalized = Normalize(root) ?? throw new ArgumentException("用户数据目录无效。", nameof(root));
        AtomicJsonFile.Write(pointerPath, new UserDataLocationRecord(normalized, DateTimeOffset.Now));
    }

    public static void ClearPointer(string pointerPath)
    {
        try { if (File.Exists(pointerPath)) File.Delete(pointerPath); }
        catch { }
    }

    /// <summary>
    /// A user data root must be an absolute path: a relative value would silently
    /// resolve against whatever working directory the process happens to have.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)); }
        catch { return null; }
    }

    public static bool PathsEqual(string? left, string? right)
    {
        string? a = Normalize(left);
        string? b = Normalize(right);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
