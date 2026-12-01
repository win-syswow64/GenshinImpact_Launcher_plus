using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

public sealed record GameUninstallOptions(bool BackupScreenshots = true, bool RemoveUserData = false);

public sealed record GameUninstallResult(string GameBiz, string InstallPath, string? ScreenshotBackupPath, long DeletedBytes);

/// <summary>
/// Removes one server's install root only.  Hard-linked files shared with a
/// different server remain valid because deleting a directory entry does not
/// delete the other link.  Screenshots are copied before removal by default.
/// </summary>
public sealed class GameUninstallService
{
    private readonly ILauncherSession _session;
    private readonly GameInstallCoordinator _coordinator;
    private readonly Func<string, string>? _backupRootFactory;

    public GameUninstallService(ILauncherSession session, GameInstallCoordinator? coordinator = null,
        Func<string, string>? backupRootFactory = null)
    {
        _session = session;
        _coordinator = coordinator ?? GameInstallCoordinator.Shared;
        _backupRootFactory = backupRootFactory;
    }

    public async Task<GameUninstallResult> UninstallAsync(
        string gameBiz, string installPath, GameUninstallOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new GameUninstallOptions();
        if (!GameBizKnownForPath(gameBiz))
            throw new ArgumentException("未知的游戏服务器。", nameof(gameBiz));
        if (!GameInstallPathPolicy.TryNormalize(installPath, out var normalized, out var pathError))
            throw new InvalidOperationException(pathError ?? "安装目录无效。");
        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException(normalized);

        var configured = _session.Data.GetExactGamePath(gameBiz);
        if (string.IsNullOrWhiteSpace(configured) || !PathsEqual(configured, normalized))
            throw new InvalidOperationException("卸载目录不是该服务器登记的安装目录，已拒绝删除未登记目录。");

        var sharedPaths = GameProfiles.All.SelectMany(x => x.GetSupportedServers())
            .Where(x => !string.Equals(x.Value, gameBiz, StringComparison.OrdinalIgnoreCase))
            .Select(x => _session.Data.GetExactGamePath(x.Value));
        if (sharedPaths.Any(x => !string.IsNullOrWhiteSpace(x) && GameInstallPathPolicy.SameOrNested(normalized, x!)))
            throw new InvalidOperationException("该目录与其他服务器目录重叠，已拒绝卸载以保护共享客户端。");

        if (_coordinator.IsPathBusy(normalized))
            throw new InvalidOperationException("该安装目录仍有任务正在运行，请先暂停或等待任务结束。");

        var identity = new GameInstallIdentity(
            gameBiz,
            normalized,
            GameStateService.GetLocalVersion(normalized)?.ToString(),
            null,
            GameDownloadMode.Auto,
            _session.Data.GetSelectedAudioLanguages(gameBiz),
            new GameBiz(gameBiz).Server,
            GameInstallOperation.Uninstall);
        using var lease = await _coordinator.AcquireAsync(identity, ct).ConfigureAwait(false);
        lease.SetState(CoordinatedTaskState.Preparing, "正在准备卸载…");

        try
        {
            // Re-check ownership after taking the same path lock used by
            // installation. A second launcher process cannot enter the gap
            // between validation, backup and recursive deletion.
            configured = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(configured) || !PathsEqual(configured, normalized))
                throw new InvalidOperationException("安装目录登记已变化，已取消卸载。");
            if (!Directory.Exists(normalized))
                throw new DirectoryNotFoundException(normalized);

            string? backup = null;
            long size = await GetDirectorySizeAsync(normalized, ct).ConfigureAwait(false);
            if (options.BackupScreenshots || !options.RemoveUserData)
            {
                var backupRoot = _backupRootFactory?.Invoke(gameBiz) ?? GetBackupRoot(gameBiz);
                if (GameInstallPathPolicy.SameOrNested(normalized, backupRoot))
                    throw new IOException("卸载备份目录位于安装目录内，已拒绝删除以保护备份。");
                backup = await BackupPreservedDataAsync(gameBiz, normalized, backupRoot,
                    options.BackupScreenshots, !options.RemoveUserData, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => Directory.Delete(normalized, recursive: true), ct).ConfigureAwait(false);
            PredownloadMarkerService.Clear(normalized);
            _session.Data.SetGamePath(gameBiz, string.Empty);
            lease.SetState(CoordinatedTaskState.Completed, "卸载完成。", 100);
            Logger.Info($"Uninstalled {gameBiz}: {normalized}; backup={backup ?? "none"}", "Install");
            return new GameUninstallResult(gameBiz, normalized, backup, size);
        }
        catch (OperationCanceledException)
        {
            lease.SetState(CoordinatedTaskState.Cancelled, "卸载已取消。", error: "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            lease.SetState(CoordinatedTaskState.Failed, "卸载失败。", error: ex.Message);
            throw;
        }
    }

    private bool GameBizKnownForPath(string gameBiz)
    {
        var biz = new GameBiz(gameBiz);
        return biz.IsKnown() && GameProfiles.FindById(biz.Game)?.GetSupportedServers().Any(x => x == biz) == true;
    }

    private static async Task<string?> BackupPreservedDataAsync(
        string gameBiz, string installPath, string backupRoot,
        bool backupScreenshots, bool backupUserData, CancellationToken ct)
    {
        var candidates = new List<string>();
        if (backupScreenshots)
        {
            var screenshotDirectories = new[] { "Screenshots", "ScreenShots", "Screenshot", "ScreenShot" }.AsEnumerable();
            if (GameProfiles.FindById(new GameBiz(gameBiz).Game)?.ScreenshotDirectory is { } directory)
                screenshotDirectories = screenshotDirectories.Prepend(directory);
            foreach (var name in screenshotDirectories)
            {
                var path = Path.Combine(installPath, name);
                if (Directory.Exists(path)) candidates.Add(path);
            }
        }
        if (backupUserData)
            foreach (var name in new[] { "UserData", "userdata" })
            {
                var path = Path.Combine(installPath, name);
                if (Directory.Exists(path)) candidates.Add(path);
            }
        if (candidates.Count == 0) return null;

        Directory.CreateDirectory(backupRoot);
        foreach (var source in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(backupRoot, Path.GetFileName(source));
            await CopyDirectoryAsync(source, destination, ct).ConfigureAwait(false);
        }
        return backupRoot;
    }

    private static string GetBackupRoot(string gameBiz)
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "UninstallBackups",
            gameBiz, DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));

    private static async Task CopyDirectoryAsync(string source, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = File.OpenRead(file);
            await using var output = File.Create(target);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
    }

    private static async Task<long> GetDirectorySizeAsync(string path, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            long size = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                try { size = checked(size + new FileInfo(file).Length); } catch { }
            }
            return size;
        }, ct).ConfigureAwait(false);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
