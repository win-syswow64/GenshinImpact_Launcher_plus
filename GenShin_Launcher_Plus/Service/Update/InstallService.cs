using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Shell;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>Uninstall information written for this launcher only.</summary>
public interface IInstallRegistry
{
    string? GetValue(string name);
    void SetValue(string name, string value);
    void DeleteTree();
}

public sealed class RegistryInstallStore : IInstallRegistry
{
    public const string RelativeRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GenshinLauncherPlus";

    public string? GetValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RelativeRoot);
        return key?.GetValue(name) as string;
    }

    public void SetValue(string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RelativeRoot);
        key?.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteTree()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(RelativeRoot, throwOnMissingSubKey: false); }
        catch (Exception ex) { Logger.Debug($"Uninstall registry cleanup skipped: {ex.GetType().Name}", "Install"); }
    }
}

/// <summary>In-memory uninstall information, used by checks and by page previews
/// so no real registry key is touched outside a real install.</summary>
public sealed class MemoryInstallRegistry : IInstallRegistry
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public int Writes { get; private set; }
    public int Deletes { get; private set; }

    public IReadOnlyDictionary<string, string> Values => _values;

    public string? GetValue(string name)
        => _values.TryGetValue(name, out string? value) ? value : null;

    public void SetValue(string name, string value)
    {
        _values[name] = value;
        Writes++;
    }

    public void DeleteTree()
    {
        Deletes++;
        _values.Clear();
    }
}

/// <summary>Start menu and desktop shortcuts. A failed shortcut never fails an install.</summary>
public interface IShortcutStore
{
    bool Create(string shortcutPath, string targetPath, string workingDirectory, string description);
    void Delete(string shortcutPath);
}

public sealed class NoShortcutStore : IShortcutStore
{
    public bool Create(string shortcutPath, string targetPath, string workingDirectory, string description) => false;
    public void Delete(string shortcutPath) { }
}

/// <summary>Records shortcut operations instead of writing real files.</summary>
public sealed class MemoryShortcutStore : IShortcutStore
{
    private readonly List<string> _created = new();
    private readonly List<string> _deleted = new();

    public IReadOnlyList<string> Created => _created;
    public IReadOnlyList<string> Deleted => _deleted;

    public bool Create(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        _created.Add(shortcutPath);
        return true;
    }

    public void Delete(string shortcutPath) => _deleted.Add(shortcutPath);
}

public sealed class ShellShortcutStore : IShortcutStore
{
    public bool Create(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shortcutPath))!);
            object? shell = CreateShell();
            if (shell is null) return false;
            object? link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { shortcutPath });
            if (link is null) return false;
            Type type = link.GetType();
            type.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { targetPath });
            type.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { workingDirectory });
            type.InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { description });
            type.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Shortcut could not be created: {ex.GetType().Name}", "Install");
            return false;
        }
    }

    public void Delete(string shortcutPath)
    {
        try { if (File.Exists(shortcutPath)) File.Delete(shortcutPath); }
        catch (Exception ex) { Logger.Debug($"Shortcut cleanup skipped: {ex.GetType().Name}", "Install"); }
    }

    private static object? CreateShell()
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        return shellType is null ? null : Activator.CreateInstance(shellType);
    }
}

/// <summary>
/// Layout facts about a launcher directory: how it is deployed and where the
/// uninstall information lives. The marker is ours, so detection never guesses
/// from another application's registry state.
/// </summary>
public sealed class LauncherInstallMarker
{
    [JsonProperty("type")]
    public string Type { get; set; } = nameof(LauncherInstallType.Portable);

    [JsonProperty("installed_at")]
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.Now;

    [JsonProperty("source")]
    public string Source { get; set; } = "";

    public const string FileName = "Install.json";

    public static string PathFor(string root) => Path.Combine(root, "Config", FileName);
}

public static class LauncherInstallLayout
{
    public static LauncherInstallation Detect(string root, string? executableName = null, string? version = null)
    {
        string full = Path.GetFullPath(root);
        string name = string.IsNullOrWhiteSpace(executableName)
            ? Path.GetFileName(Environment.ProcessPath) ?? "GenshinLauncherPlus.exe"
            : executableName!;
        string exe = Path.Combine(full, name);
        string ver = version ?? typeof(LauncherInstallLayout).Assembly.GetName().Version?.ToString() ?? "";

        string markerPath = LauncherInstallMarker.PathFor(full);
        try
        {
            if (File.Exists(markerPath))
            {
                var marker = JsonConvert.DeserializeObject<LauncherInstallMarker>(File.ReadAllText(markerPath));
                if (marker is not null && Enum.TryParse<LauncherInstallType>(marker.Type, true, out var parsed))
                    return new LauncherInstallation(full, exe, parsed, $"安装标记 {LauncherInstallMarker.FileName}", ver);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"Install marker could not be read: {ex.GetType().Name}", "Install");
        }

        if (IsSystemProgramDirectory(full))
            return new LauncherInstallation(full, exe, LauncherInstallType.Setup, "位于系统程序目录", ver);
        return new LauncherInstallation(full, exe, LauncherInstallType.Portable, "未发现安装标记且不在系统程序目录", ver);
    }

    public static bool IsSystemProgramDirectory(string path)
    {
        foreach (string folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                 })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>True when the path is inside (or contains) one of the protected roots,
    /// such as a game installation directory. Install and uninstall both refuse these.</summary>
    public static bool OverlapsProtectedPath(string path, IEnumerable<string> reservedPaths, out string conflict)
    {
        conflict = "";
        string candidate = Path.GetFullPath(path);
        foreach (string reserved in reservedPaths)
        {
            if (string.IsNullOrWhiteSpace(reserved)) continue;
            string other;
            try { other = Path.GetFullPath(reserved); }
            catch { continue; }
            if (string.Equals(candidate, other, StringComparison.OrdinalIgnoreCase)
                || IsInside(candidate, other) || IsInside(other, candidate))
            {
                conflict = other;
                return true;
            }
        }
        return false;
    }

    private static bool IsInside(string path, string root)
    {
        string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record InstallRequest(
    string SourceRoot,
    string TargetRoot,
    LauncherInstallType Type = LauncherInstallType.Portable,
    bool StartMenuShortcut = true,
    bool DesktopShortcut = false,
    bool RemoveSourceAfterInstall = false);

public sealed record InstallPlan(
    bool CanInstall,
    string Message,
    int FileCount,
    long Bytes,
    string SourceRoot,
    string TargetRoot,
    string UserDataRoot,
    bool UserDataInsideSource,
    bool Overwrite,
    IReadOnlyList<string> Warnings)
{
    public static InstallPlan Blocked(string message)
        => new(false, message, 0, 0, "", "", "", false, false, Array.Empty<string>());
}

public sealed record InstallResult(bool Success, string Message, int CopiedFiles, string UserDataRoot, bool SourceRemoved)
{
    public static InstallResult Failure(string message) => new(false, message, 0, "", false);
}

/// <summary>
/// Installs, migrates and uninstalls this launcher only. Game directories and user
/// data are treated as external state: an install never writes into them and an
/// uninstall never removes them unless the caller asks for the user data explicitly.
/// </summary>
public sealed class InstallService
{
    private readonly IInstallRegistry _registry;
    private readonly IShortcutStore _shortcuts;
    private readonly IReadOnlyList<string> _reservedPaths;
    private readonly string _executableName;

    public InstallService(
        IInstallRegistry? registry = null,
        IShortcutStore? shortcuts = null,
        IReadOnlyList<string>? reservedPaths = null,
        string? executableName = null)
    {
        _registry = registry ?? new RegistryInstallStore();
        _shortcuts = shortcuts ?? new NoShortcutStore();
        _reservedPaths = reservedPaths ?? Array.Empty<string>();
        _executableName = string.IsNullOrWhiteSpace(executableName)
            ? Path.GetFileName(Environment.ProcessPath) ?? "GenshinLauncherPlus.exe"
            : executableName!;
    }

    public static readonly string[] SkipOnInstall = { "UserData", "Logs", "Config\\Update", ".git" };

    public InstallPlan Plan(InstallRequest request, string userDataRoot)
    {
        if (string.IsNullOrWhiteSpace(request.TargetRoot) || !Path.IsPathFullyQualified(request.TargetRoot))
            return InstallPlan.Blocked("请选择绝对路径作为安装目录。");

        string source = Path.GetFullPath(request.SourceRoot);
        string target = Path.GetFullPath(request.TargetRoot);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            return InstallPlan.Blocked("安装目录与当前目录相同，无需安装。");
        if (IsInside(target, source))
            return InstallPlan.Blocked("安装目录不能位于当前目录内部。");
        if (LauncherInstallLayout.OverlapsProtectedPath(target, _reservedPaths, out string conflict))
            return InstallPlan.Blocked($"安装目录与受保护的位置重叠：{conflict}。");

        bool userDataInside = !string.IsNullOrWhiteSpace(userDataRoot) && IsInside(userDataRoot, source);
        var warnings = new List<string>();

        var files = EnumerateInstallFiles(source).ToList();
        if (files.Count == 0) return InstallPlan.Blocked("当前目录没有可安装的文件。");
        if (!files.Any(x => string.Equals(Path.GetFileName(x), _executableName, StringComparison.OrdinalIgnoreCase)))
            return InstallPlan.Blocked($"当前目录缺少主程序 {_executableName}，已拒绝安装。");

        long bytes = 0;
        foreach (string file in files)
        {
            try { bytes += new FileInfo(file).Length; }
            catch { }
        }

        bool overwrite = false;
        if (Directory.Exists(target))
        {
            bool empty = !Directory.EnumerateFileSystemEntries(target).Any();
            bool existingLauncher = File.Exists(Path.Combine(target, _executableName));
            if (!empty && !existingLauncher)
                return InstallPlan.Blocked("目标目录非空且不是本启动器目录，已拒绝覆盖。");
            overwrite = !empty;
        }

        string? spaceError = CheckFreeSpace(target, bytes);
        if (spaceError is not null) return InstallPlan.Blocked(spaceError);

        if (userDataInside && request.RemoveSourceAfterInstall)
            return InstallPlan.Blocked("用户数据仍在当前目录内，无法在安装后删除原目录；请先迁移用户数据或取消该选项。");
        if (userDataInside)
            warnings.Add($"用户数据仍在 {userDataRoot}，安装后会写入指向该位置的记录，不会复制或删除。");
        if (overwrite) warnings.Add("目标目录已有本启动器，将按覆盖升级处理（用户数据不受影响）。");

        string message = $"{(overwrite ? "覆盖升级" : "全新安装")}到 {target}：{files.Count} 个文件，"
                         + $"{CacheCleanupResult.FormatSize(bytes)}，作为 {request.Type} 安装。";
        return new InstallPlan(true, message, files.Count, bytes, source, target, userDataRoot, userDataInside, overwrite, warnings);
    }

    public async Task<InstallResult> InstallAsync(
        InstallPlan plan,
        InstallRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!plan.CanInstall) return InstallResult.Failure(plan.Message);

        try
        {
            Directory.CreateDirectory(plan.TargetRoot);
            int copied = 0;
            foreach (string file in EnumerateInstallFiles(plan.SourceRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(plan.SourceRoot, file);
                string? target = UpdatePaths.Combine(plan.TargetRoot, relative.Replace('/', '\\'));
                if (target is null) return InstallResult.Failure($"安装路径不安全：{relative}。");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                string expected = await UpdateHashes.ComputeFileAsync(file, cancellationToken).ConfigureAwait(false);
                File.Copy(file, target, true);
                var (ok, _) = await UpdateHashes.VerifyFileAsync(target, 0, expected, cancellationToken).ConfigureAwait(false);
                if (!ok) return InstallResult.Failure($"复制校验失败：{relative}，安装目录可能不完整。");
                copied++;
            }

            string userDataRoot = plan.UserDataRoot;
            if (plan.UserDataInsideSource)
            {
                // The user data stays where it is; the new installation points at it.
                Shell.UserDataLocation.WritePointer(Path.Combine(plan.TargetRoot, "Config", Shell.UserDataLocation.PointerFileName), userDataRoot);
            }

            WriteMarker(plan.TargetRoot, request.Type, plan.SourceRoot);
            WriteUninstallEntry(plan.TargetRoot, request);

            bool sourceRemoved = false;
            if (request.RemoveSourceAfterInstall)
                sourceRemoved = TryRemoveSource(plan.SourceRoot);

            string message = $"已安装 {copied} 个文件到 {plan.TargetRoot}。"
                             + (sourceRemoved ? " 原目录已删除。" : "")
                             + (plan.Warnings.Count > 0 ? " " + string.Join(" ", plan.Warnings) : "");
            return new InstallResult(true, message, copied, userDataRoot, sourceRemoved);
        }
        catch (OperationCanceledException)
        {
            return InstallResult.Failure("安装已取消。");
        }
        catch (Exception ex)
        {
            Logger.Error($"Install failed: {ex.GetType().Name}: {ex.Message}", "Install");
            return InstallResult.Failure($"安装失败：{ex.Message}");
        }
    }

    public void WriteMarker(string root, LauncherInstallType type, string source)
    {
        try
        {
            string path = LauncherInstallMarker.PathFor(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(new LauncherInstallMarker
            {
                Type = type.ToString(),
                Source = source,
                InstalledAt = DateTimeOffset.Now,
            }, Formatting.Indented));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Install marker could not be written: {ex.GetType().Name}", "Install");
        }
    }

    private void WriteUninstallEntry(string root, InstallRequest request)
    {
        try
        {
            long bytes = 0;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(file).Length; }
                catch { }
            }

            string executable = Path.Combine(root, _executableName);
            _registry.SetValue("DisplayName", "原神启动器Plus");
            _registry.SetValue("DisplayVersion", typeof(InstallService).Assembly.GetName().Version?.ToString() ?? "");
            _registry.SetValue("Publisher", "Catboss");
            _registry.SetValue("InstallLocation", root);
            _registry.SetValue("DisplayIcon", executable);
            _registry.SetValue("UninstallString", $"\"{executable}\" --uninstall");
            _registry.SetValue("QuietUninstallString", $"\"{executable}\" --uninstall --quiet");
            _registry.SetValue("EstimatedSize", (bytes / 1024).ToString(CultureInfo.InvariantCulture));
            _registry.SetValue("NoModify", "1");
            _registry.SetValue("NoRepair", "1");

            if (request.StartMenuShortcut)
                _shortcuts.Create(StartMenuShortcutPath(), executable, root, "原神启动器Plus");
            if (request.DesktopShortcut)
                _shortcuts.Create(DesktopShortcutPath(), executable, root, "原神启动器Plus");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Uninstall entry could not be written: {ex.GetType().Name}", "Install");
        }
    }

    public static string StartMenuShortcutPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "原神启动器Plus.lnk");

    public static string DesktopShortcutPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "原神启动器Plus.lnk");

    public IEnumerable<string> EnumerateInstallFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (SkipOnInstall.Any(skip => relative.StartsWith(skip, StringComparison.OrdinalIgnoreCase))) continue;
            if (LauncherInstallMarker.FileName.Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)) continue;
            yield return file;
        }
    }

    private bool TryRemoveSource(string source)
    {
        try
        {
            Directory.Delete(source, true);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Source directory could not be removed: {ex.GetType().Name}", "Install");
            return false;
        }
    }

    private static string? CheckFreeSpace(string target, long requiredBytes)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(target));
            if (string.IsNullOrWhiteSpace(root)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            long needed = requiredBytes + 16L * 1024 * 1024;
            return drive.AvailableFreeSpace >= needed
                ? null
                : $"目标磁盘可用空间不足：需要 {CacheCleanupResult.FormatSize(needed)}，可用 {CacheCleanupResult.FormatSize(drive.AvailableFreeSpace)}。";
        }
        catch
        {
            return null;
        }
    }

    private static bool IsInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record UninstallRequest(
    string InstallRoot,
    string UserDataRoot,
    bool RemoveUserData = false,
    bool RemoveShortcuts = true);

public sealed record UninstallPlan(
    bool CanUninstall,
    string Message,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Blocked,
    bool UserDataWillBeRemoved,
    long Bytes)
{
    /// <summary>Named Refused because <see cref="Blocked"/> is the list of kept user data files.</summary>
    public static UninstallPlan Refused(string message)
        => new(false, message, Array.Empty<string>(), Array.Empty<string>(), false, 0);
}

public sealed record UninstallResult(bool Success, string Message, int DeletedFiles, IReadOnlyList<string> Remaining)
{
    public bool NeedsRestart => Remaining.Count > 0;
}

/// <summary>
/// Removes only this launcher. Game directories are never touched because they are
/// outside the installation root, and user data is kept unless it explicitly lives
/// inside the installation root and the caller asked for its removal.
/// </summary>
public sealed class UninstallService
{
    public const string PendingFileName = "uninstall-pending.json";

    private readonly IInstallRegistry _registry;
    private readonly IShortcutStore _shortcuts;
    private readonly IReadOnlyList<string> _reservedPaths;

    public UninstallService(IInstallRegistry? registry = null, IShortcutStore? shortcuts = null, IReadOnlyList<string>? reservedPaths = null)
    {
        _registry = registry ?? new RegistryInstallStore();
        _shortcuts = shortcuts ?? new NoShortcutStore();
        _reservedPaths = reservedPaths ?? Array.Empty<string>();
    }

    public static string PendingPathFor(string installRoot)
        => Path.Combine(installRoot, "Config", PendingFileName);

    public UninstallPlan Plan(UninstallRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InstallRoot) || !Path.IsPathFullyQualified(request.InstallRoot))
            return UninstallPlan.Refused("安装目录无效。");
        string root = Path.GetFullPath(request.InstallRoot);
        if (!Directory.Exists(root)) return UninstallPlan.Refused("安装目录不存在。");
        if (LauncherInstallLayout.OverlapsProtectedPath(root, _reservedPaths, out string conflict))
            return UninstallPlan.Refused($"安装目录与受保护的位置重叠：{conflict}，已拒绝卸载。");

        bool userDataInside = !string.IsNullOrWhiteSpace(request.UserDataRoot)
                              && IsInside(request.UserDataRoot, root);
        bool removeUserData = request.RemoveUserData && userDataInside;

        var files = new List<string>();
        var blocked = new List<string>();
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (!removeUserData && relative.StartsWith("UserData", StringComparison.OrdinalIgnoreCase))
            {
                blocked.Add(relative);
                continue;
            }
            files.Add(relative);
            try { bytes += new FileInfo(file).Length; }
            catch { }
        }

        var warnings = new List<string>();
        if (userDataInside && !request.RemoveUserData)
            warnings.Add($"用户数据位于安装目录内（{request.UserDataRoot}），将保留。");
        if (!userDataInside && !string.IsNullOrWhiteSpace(request.UserDataRoot))
            warnings.Add($"用户数据位于安装目录之外（{request.UserDataRoot}），不会被删除。");

        string message = $"将删除 {files.Count} 个文件（{CacheCleanupResult.FormatSize(bytes)}）"
                         + (blocked.Count > 0 ? $"，保留 {blocked.Count} 个用户数据文件" : "")
                         + (warnings.Count > 0 ? "。" + string.Join(" ", warnings) : "。");
        return new UninstallPlan(true, message, files, blocked, removeUserData, bytes);
    }

    public UninstallResult Uninstall(UninstallRequest request, UninstallPlan plan)
    {
        if (!plan.CanUninstall) return new UninstallResult(false, plan.Message, 0, Array.Empty<string>());

        string root = Path.GetFullPath(request.InstallRoot);
        if (request.RemoveUserData && plan.UserDataWillBeRemoved) TryDelete(Path.Combine(root, "UserData"));

        _registry.DeleteTree();
        if (request.RemoveShortcuts)
        {
            _shortcuts.Delete(InstallService.StartMenuShortcutPath());
            _shortcuts.Delete(InstallService.DesktopShortcutPath());
        }

        int deleted = 0;
        var remaining = new List<string>();
        foreach (string relative in plan.Files)
        {
            string? target = UpdatePaths.Combine(root, relative);
            if (target is null) continue;
            try
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                    deleted++;
                }
            }
            catch
            {
                remaining.Add(relative);
            }
        }

        foreach (string directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(x => x.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch { }
        }

        if (remaining.Count > 0)
            WritePending(root, remaining);

        string message = $"已删除 {deleted} 个文件。"
                         + (remaining.Count > 0 ? $" 有 {remaining.Count} 个文件正在使用，退出后由维护程序完成。" : " 卸载已完成。");
        return new UninstallResult(remaining.Count == 0, message, deleted, remaining);
    }

    /// <summary>Finishes an uninstall that could not delete everything while the
    /// launcher was running. Called by the uninstall agent and on the next start.</summary>
    public UninstallResult CompletePending(string installRoot)
    {
        string pending = PendingPathFor(installRoot);
        if (!File.Exists(pending)) return new UninstallResult(true, "没有待完成的卸载。", 0, Array.Empty<string>());
        List<string>? list;
        try
        {
            list = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(pending));
        }
        catch
        {
            list = null;
        }

        var remaining = new List<string>();
        int deleted = 0;
        foreach (string relative in list ?? new List<string>())
        {
            string? target = UpdatePaths.Combine(installRoot, relative);
            if (target is null) continue;
            try
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                    deleted++;
                }
            }
            catch
            {
                remaining.Add(relative);
            }
        }

        if (remaining.Count == 0)
        {
            try { File.Delete(pending); } catch { }
            TryDeleteRemainingDirectories(installRoot);
        }
        else
        {
            WritePending(installRoot, remaining);
        }
        return new UninstallResult(remaining.Count == 0, $"待完成的卸载处理了 {deleted} 个文件。", deleted, remaining);
    }

    private void WritePending(string root, IReadOnlyList<string> remaining)
    {
        try
        {
            string path = PendingPathFor(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(remaining, Formatting.Indented));
        }
        catch (Exception ex)
        {
            Logger.Debug($"Pending uninstall list could not be written: {ex.GetType().Name}", "Install");
        }
    }

    private static void TryDeleteRemainingDirectories(string root)
    {
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(x => x.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) { Logger.Warn($"User data could not be removed: {ex.GetType().Name}", "Install"); }
    }

    private static bool IsInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record UninstallAgentOptions(string InstallRoot, int ProcessId, string? UserDataRoot, bool RemoveUserData)
{
    public const string SwitchName = "--uninstall";

    public static string BuildCommandLine(UninstallAgentOptions options)
        => string.Join(" ", new[]
        {
            SwitchName,
            "--install", UpdateAgentOptions.Quote(options.InstallRoot),
            "--pid", options.ProcessId.ToString(CultureInfo.InvariantCulture),
            options.RemoveUserData ? "--remove-user-data" : "",
            string.IsNullOrWhiteSpace(options.UserDataRoot) ? "" : "--user-data " + UpdateAgentOptions.Quote(options.UserDataRoot!),
        }.Where(x => x.Length > 0));

    public static bool TryParse(string[]? args, out UninstallAgentOptions? options, out string error)
    {
        options = null;
        error = "";
        if (args is null || args.Length == 0 || !string.Equals(args[0], SwitchName, StringComparison.OrdinalIgnoreCase))
        {
            error = "不是卸载代理调用。";
            return false;
        }

        string? install = null, userData = null;
        int pid = 0;
        bool removeUserData = false;
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i].Trim().Trim('"').ToLowerInvariant();
            switch (name)
            {
                case "--install":
                case "--pid":
                case "--user-data":
                    if (i + 1 >= args.Length) { error = $"{name} 缺少取值。"; return false; }
                    string value = args[++i].Trim().Trim('"');
                    if (name == "--install") install = value;
                    else if (name == "--user-data") userData = value;
                    else if (!int.TryParse(value, out pid) || pid < 0) { error = "进程号无效。"; return false; }
                    break;
                case "--remove-user-data":
                    removeUserData = true;
                    break;
                case "--quiet":
                    break;
                default:
                    error = $"不支持的参数：{name}。";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(install)) { error = "--install 不能为空。"; return false; }
        if (!Path.IsPathFullyQualified(install)) { error = "--install 必须是绝对路径。"; return false; }
        options = new UninstallAgentOptions(install, pid, userData, removeUserData);
        return true;
    }
}

/// <summary>
/// Finishes an uninstall after the launcher exited. It runs from a temporary copy of
/// the executable, so the files inside the installation are free to be deleted.
/// </summary>
public static class UninstallAgent
{
    public static async Task<int> RunAsync(string[] args, IReadOnlyList<string>? reservedPaths = null)
    {
        if (!UninstallAgentOptions.TryParse(args, out var options, out string error) || options is null)
        {
            Console.Error.WriteLine(error);
            return UpdateAgent.InvalidArguments;
        }

        try
        {
            await UpdateAgent.WaitForLauncherExitAsync(options.ProcessId).ConfigureAwait(false);
            var service = new UninstallService(reservedPaths: reservedPaths);
            var request = new UninstallRequest(options.InstallRoot, options.UserDataRoot ?? "", options.RemoveUserData);
            var plan = service.Plan(request);
            if (!plan.CanUninstall)
            {
                Console.Error.WriteLine(plan.Message);
                return UpdateAgent.Failed;
            }

            var result = service.Uninstall(request, plan);
            result = service.CompletePending(options.InstallRoot);
            if (!result.NeedsRestart)
            {
                // Nothing is left inside, and this agent runs from a temporary copy, so
                // the installation directory itself can be removed as well.
                try { if (Directory.Exists(options.InstallRoot)) Directory.Delete(options.InstallRoot, true); }
                catch (Exception ex) { Logger.Debug($"Install directory cleanup skipped: {ex.GetType().Name}", "Install"); }
            }
            Console.WriteLine(result.Message);
            return result.NeedsRestart ? UpdateAgent.Failed : UpdateAgent.Success;
        }
        catch (Exception ex)
        {
            Logger.Error($"Uninstall agent failed: {ex.GetType().Name}: {ex.Message}", "Install");
            Console.Error.WriteLine(ex.Message);
            return UpdateAgent.Failed;
        }
    }

    /// <summary>Copies the running launcher into a temporary folder and returns the
    /// process that will remove the installation once this launcher exits.</summary>
    public static Process? Start(UninstallAgentOptions options, string currentExecutable)
    {
        try
        {
            string folder = Path.Combine(Path.GetTempPath(), "GLP-Uninstall-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            string agent = Path.Combine(folder, Path.GetFileName(currentExecutable));
            File.Copy(currentExecutable, agent, true);

            return Process.Start(new ProcessStartInfo
            {
                FileName = agent,
                Arguments = UninstallAgentOptions.BuildCommandLine(options),
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Logger.Error($"Uninstall agent could not be started: {ex.GetType().Name}", "Install");
            return null;
        }
    }
}
