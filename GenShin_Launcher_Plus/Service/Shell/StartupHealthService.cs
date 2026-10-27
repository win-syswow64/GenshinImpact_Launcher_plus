using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.Service.Shell;

public enum HealthSeverity
{
    Info,
    Warning,
    Error,
}

public sealed record HealthCheck(string Id, HealthSeverity Severity, string Message);

public sealed record StartupHealthReport(bool IsFirstRun, IReadOnlyList<HealthCheck> Checks)
{
    public bool HasBlockingProblem => Checks.Any(x => x.Severity == HealthSeverity.Error);

    public IReadOnlyList<HealthCheck> Problems
        => Checks.Where(x => x.Severity != HealthSeverity.Info).ToArray();

    public string Summary
    {
        get
        {
            var problems = Problems;
            if (problems.Count > 0) return string.Join(" ", problems.Select(x => x.Message));
            return IsFirstRun ? "首次运行检查通过。" : "启动检查通过。";
        }
    }
}

/// <summary>
/// Startup checks for the cases that must not destroy state: a first run, a
/// read-only or missing data location, and a configured game directory whose disk
/// is not attached. Problems are reported; nothing is cleared or rewritten, so an
/// unplugged drive never costs the user their configuration.
/// </summary>
public sealed class StartupHealthService
{
    private readonly string _baseDirectory;
    private readonly Func<GameBiz, string?> _resolveInstallPath;
    private readonly Func<bool>? _isProtocolRegistered;
    private readonly string _userDataRoot;

    public StartupHealthService(
        string? baseDirectory = null,
        Func<GameBiz, string?>? resolveInstallPath = null,
        Func<bool>? isProtocolRegistered = null,
        string? userDataRoot = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);
        _resolveInstallPath = resolveInstallPath ?? (_ => null);
        _isProtocolRegistered = isProtocolRegistered;
        _userDataRoot = string.IsNullOrWhiteSpace(userDataRoot)
            ? UserDataLocation.Resolve()
            : Path.GetFullPath(userDataRoot);
    }

    public string ConfigRoot => Path.Combine(_baseDirectory, "Config");

    public string FirstRunMarkerPath => Path.Combine(ConfigRoot, "first-run.json");

    public bool IsFirstRun => !File.Exists(FirstRunMarkerPath);

    /// <summary>Creates the default directories and the first-run marker; never imports other applications' data.</summary>
    public bool EnsureDefaults()
    {
        bool created = false;
        foreach (string directory in new[] { ConfigRoot, _userDataRoot, Path.Combine(_userDataRoot, "Library") })
        {
            try
            {
                if (Directory.Exists(directory)) continue;
                Directory.CreateDirectory(directory);
                created = true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Unable to create {directory}: {ex.Message}", "Startup");
            }
        }

        if (!File.Exists(FirstRunMarkerPath))
        {
            try
            {
                AtomicJsonFile.Write(FirstRunMarkerPath, new { created_at = DateTimeOffset.Now });
                created = true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Unable to write the first-run marker: {ex.Message}", "Startup");
            }
        }
        return created;
    }

    public StartupHealthReport Evaluate()
    {
        var checks = new List<HealthCheck>();
        bool firstRun = IsFirstRun;

        checks.Add(firstRun
            ? new HealthCheck("first-run", HealthSeverity.Info, "首次运行：已创建默认配置，不会导入其他启动器的数据。")
            : new HealthCheck("first-run", HealthSeverity.Info, "已存在启动器配置。"));

        checks.Add(ProbeWritable("config-writable", ConfigRoot, "配置目录"));
        checks.Add(ProbeWritable("data-writable", _userDataRoot, "用户数据目录"));

        if (UserDataLocation.TryReadPointer(UserDataLocation.PointerPath, out string? pointerRoot, out string? pointerError)
            && pointerRoot is not null
            && !Directory.Exists(pointerRoot))
        {
            checks.Add(new HealthCheck("data-location", HealthSeverity.Warning,
                $"记录的用户数据目录当前不可用（{pointerRoot}），已回退到默认目录，记录不会被清除。"));
        }
        else if (pointerError is not null)
        {
            checks.Add(new HealthCheck("data-location", HealthSeverity.Warning, pointerError));
        }

        foreach (var biz in EnumerateConfiguredGames())
        {
            string path = _resolveInstallPath(biz)!;
            string? drive = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(drive) && !Directory.Exists(drive))
            {
                checks.Add(new HealthCheck($"game-path-{biz.Value}", HealthSeverity.Warning,
                    $"{biz.Value} 所在磁盘当前不可用，路径配置已保留。"));
                continue;
            }
            if (!Directory.Exists(path))
            {
                checks.Add(new HealthCheck($"game-path-{biz.Value}", HealthSeverity.Warning,
                    $"{biz.Value} 的安装目录不存在：{path}。"));
            }
        }

        if (_isProtocolRegistered is not null)
        {
            bool registered = false;
            try { registered = _isProtocolRegistered(); }
            catch { }
            checks.Add(new HealthCheck("protocol", HealthSeverity.Info,
                registered ? "快捷启动链接已注册。" : "快捷启动链接未注册，可在工具与界面配置中开启。"));
        }

        return new StartupHealthReport(firstRun, checks);
    }

    private IEnumerable<GameBiz> EnumerateConfiguredGames()
    {
        foreach (var profile in GameProfiles.All)
        {
            foreach (var biz in profile.GetSupportedServers())
            {
                string? path = null;
                try { path = _resolveInstallPath(biz); }
                catch { }
                if (!string.IsNullOrWhiteSpace(path)) yield return biz;
            }
        }
    }

    private static HealthCheck ProbeWritable(string id, string directory, string label)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new HealthCheck(id, HealthSeverity.Info, $"{label}可写。");
        }
        catch (Exception ex)
        {
            return new HealthCheck(id, HealthSeverity.Error,
                $"{label}不可写（{directory}）：{ex.Message}。请检查权限或改用其他数据目录。");
        }
    }
}
