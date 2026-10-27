using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.Service.Shell;

public enum ShellActionKind
{
    None,
    StartGame,
    TrackPlaytime,
    OpenFeature,
}

/// <summary>A parsed, already-validated protocol request.</summary>
public sealed record ShellAction(
    ShellActionKind Kind,
    string GameBiz = "",
    string? InstallPath = null,
    int? ProcessId = null,
    string? Destination = null)
{
    public string Description => Kind switch
    {
        ShellActionKind.StartGame => $"启动 {GameBiz}" + (InstallPath is null ? "" : $"（{InstallPath}）"),
        ShellActionKind.TrackPlaytime => $"跟踪 {GameBiz} 的时长" + (ProcessId is null ? "" : $"（PID {ProcessId}）"),
        ShellActionKind.OpenFeature => $"打开功能 {Destination}",
        _ => "无操作",
    };
}

public sealed record ShellActionParseResult(bool Accepted, ShellAction? Action, string Message);

/// <summary>
/// Parses launcher protocol links. Only the three defined actions are accepted,
/// every payload is validated (known GameBiz, whitelisted destination, numeric
/// PID) and the parsed values are handed to the existing launch/route code - the
/// URL is never concatenated into a command line or a shell string.
/// </summary>
public static class ShellActionParser
{
    public const string ProtocolName = "genshinlauncherplus";
    public const string ProtocolPrefix = ProtocolName + "://";

    private static readonly string[] AllowedQueryKeys = { "install_path", "pid" };

    public static ShellActionParseResult Parse(string? argument, IReadOnlyCollection<string>? knownDestinations = null)
    {
        if (string.IsNullOrWhiteSpace(argument))
            return new ShellActionParseResult(false, null, "没有可解析的启动参数。");

        string text = argument.Trim().Trim('"');
        if (!text.StartsWith(ProtocolPrefix, StringComparison.OrdinalIgnoreCase))
            return new ShellActionParseResult(false, null, "不是启动器协议链接。");

        if (text.Length > 2048)
            return new ShellActionParseResult(false, null, "启动链接过长，已拒绝。");

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return new ShellActionParseResult(false, null, "启动链接格式无效。");

        var query = ParseQuery(uri.Query);
        foreach (string key in query.Keys)
        {
            if (!AllowedQueryKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                return new ShellActionParseResult(false, null, $"启动链接包含不支持的参数：{key}。");
        }

        string host = uri.Host.ToLowerInvariant();
        string[] segments = uri.AbsolutePath.Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        switch (host)
        {
            case "startgame":
            {
                if (segments.Length != 1) return new ShellActionParseResult(false, null, "启动链接缺少游戏标识。");
                var biz = new GameBiz(segments[0]);
                if (!biz.IsKnown()) return new ShellActionParseResult(false, null, $"未知的游戏或区服：{segments[0]}。");
                string? installPath = query.GetValueOrDefault("install_path");
                if (installPath is not null && !IsSafePath(installPath))
                    return new ShellActionParseResult(false, null, "安装路径无效。");
                return new ShellActionParseResult(true,
                    new ShellAction(ShellActionKind.StartGame, biz.Value, installPath), "将启动游戏。");
            }
            case "time":
            {
                if (segments.Length != 1) return new ShellActionParseResult(false, null, "时长跟踪链接缺少游戏标识。");
                var biz = new GameBiz(segments[0]);
                if (!biz.IsKnown()) return new ShellActionParseResult(false, null, $"未知的游戏或区服：{segments[0]}。");
                int? pid = null;
                if (query.GetValueOrDefault("pid") is { Length: > 0 } rawPid)
                {
                    if (!int.TryParse(rawPid, out int parsed) || parsed <= 0)
                        return new ShellActionParseResult(false, null, "进程号无效。");
                    pid = parsed;
                }
                return new ShellActionParseResult(true,
                    new ShellAction(ShellActionKind.TrackPlaytime, biz.Value, ProcessId: pid), "将跟踪游戏时长。");
            }
            case "open":
            {
                if (segments.Length != 1) return new ShellActionParseResult(false, null, "启动链接缺少功能标识。");
                string destination = segments[0];
                if (knownDestinations is not null && !knownDestinations.Contains(destination, StringComparer.OrdinalIgnoreCase))
                    return new ShellActionParseResult(false, null, $"未定义的功能入口：{destination}。");
                return new ShellActionParseResult(true,
                    new ShellAction(ShellActionKind.OpenFeature, Destination: destination), "将打开功能页面。");
            }
            default:
                return new ShellActionParseResult(false, null, $"不支持的操作：{host}。");
        }
    }

    /// <summary>Sample links shown in the UI; they use the same parser as real input.</summary>
    public static IReadOnlyList<string> BuildSamples(string gameBiz)
    {
        var biz = new GameBiz(gameBiz).IsKnown() ? gameBiz : GameBiz.genshin_cn;
        return new[]
        {
            $"{ProtocolPrefix}startgame/{biz}",
            $"{ProtocolPrefix}open/home",
        };
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = part.IndexOf('=');
            string key = index < 0 ? part : part[..index];
            string value = index < 0 ? "" : part[(index + 1)..];
            if (key.Length == 0) continue;
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace("+", " "));
        }
        return result;
    }

    private static bool IsSafePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0) return false;
        try { return Path.IsPathFullyQualified(path.Trim()); }
        catch { return false; }
    }
}

public interface IProtocolRegistry
{
    string? GetValue(string relativeKey, string name);
    void SetValue(string relativeKey, string name, string value);
    void DeleteTree();
}

/// <summary>Writes the protocol registration under HKCU, so no elevation is needed.</summary>
public sealed class RegistryProtocolStore : IProtocolRegistry
{
    public const string RelativeRoot = @"Software\Classes\" + ShellActionParser.ProtocolName;

    public string? GetValue(string relativeKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Combine(relativeKey));
        return key?.GetValue(name) as string;
    }

    public void SetValue(string relativeKey, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Combine(relativeKey));
        key?.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteTree()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(RelativeRoot, throwOnMissingSubKey: false); }
        catch (Exception ex) { Logger.Debug($"Protocol registry cleanup skipped: {ex.GetType().Name}", "Protocol"); }
    }

    private static string Combine(string relativeKey)
        => string.IsNullOrWhiteSpace(relativeKey) ? RelativeRoot : RelativeRoot + "\\" + relativeKey;
}

/// <summary>
/// Registers the launcher's own protocol. The registration persists like any
/// other file association: it is removed only when the user turns it off, and the
/// stored command always points at the current executable with a single %1
/// argument.
/// </summary>
public sealed class UrlProtocolService
{
    private readonly IProtocolRegistry _registry;
    private readonly Func<string> _executablePath;

    public UrlProtocolService(IProtocolRegistry? registry = null, Func<string>? executablePath = null)
    {
        _registry = registry ?? new RegistryProtocolStore();
        _executablePath = executablePath ?? (() => Environment.ProcessPath ?? "");
    }

    public static string BuildCommand(string executablePath) => $"\"{executablePath}\" \"%1\"";

    public bool IsRegistered()
    {
        string? command = _registry.GetValue(@"Shell\Open\Command", "");
        if (string.IsNullOrWhiteSpace(command)) return false;
        string executable = _executablePath();
        return executable.Length > 0
            && command.Contains(executable, StringComparison.OrdinalIgnoreCase)
            && command.Contains("%1", StringComparison.Ordinal);
    }

    public bool Register(out string message)
    {
        string executable = _executablePath();
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            message = "无法定位启动器可执行文件，协议未注册。";
            return false;
        }

        try
        {
            _registry.DeleteTree();
            _registry.SetValue("", "", $"URL:{ShellActionParser.ProtocolName} Protocol");
            _registry.SetValue("", "URL Protocol", "");
            _registry.SetValue("DefaultIcon", "", $"{executable},1");
            _registry.SetValue(@"Shell\Open\Command", "", BuildCommand(executable));

            if (!IsRegistered())
            {
                message = "协议注册未生效，请稍后重试。";
                return false;
            }
            message = $"已注册 {ShellActionParser.ProtocolPrefix} 链接。";
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Protocol registration failed: {ex.Message}", "Protocol");
            message = $"协议注册失败：{ex.Message}";
            return false;
        }
    }

    public void Unregister()
        => _registry.DeleteTree();
}
