using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.ViewModels;

internal static class BackgroundTasksTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-background-tasks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var data = new DataModel(Path.Combine(root, "settings.ini"));
        var session = new LauncherSession(data);
        var coordinator = new GameInstallCoordinator();
        var installService = new GameInstallService(session, coordinator);
        var runningGames = new RunningGameService(_ => null, new EmptyProcessSource(), new EmptyForegroundSource());
        var identity = new GameInstallIdentity(
            "genshin_cn", Path.Combine(root, "Genshin Impact"), "5.9.0", "6.0.0",
            GameDownloadMode.Chunk, Array.Empty<string>(), "cn", GameInstallOperation.Update);
        var lease = await coordinator.AcquireAsync(identity);
        lease.SetState(CoordinatedTaskState.Downloading, "正在下载游戏资源…", 42);
        lease.SetController(_ => Task.FromResult(new GameInstallControlResult(true)));
        var viewModel = new BackgroundTasksViewModel(coordinator, installService, runningGames, session);
        try
        {
            check("Background tasks auto-open defaults to off", !data.GetBackgroundTasksAutoOpen());
            check("Background tasks page reads shared coordinator tasks",
                viewModel.Tasks.Count == 1 && viewModel.Tasks[0].TaskId == lease.TaskId);
            var published = viewModel.Tasks[0].Snapshot;
            var initial = published with { TaskId = Guid.NewGuid(), Identity = published.Identity with { SourceVersion = null, TargetVersion = null } };
            var mirrored = GameInstallService.PreserveWorkerSnapshot(initial, published);
            var finalMirror = GameInstallService.PreserveWorkerSnapshot(mirrored, null) with { State = CoordinatedTaskState.Failed };
            check("Worker exit preserves resolved target version and mirror identity", finalMirror.TaskId == initial.TaskId && new BackgroundTaskRow(finalMirror).VersionText.Contains("6.0.0", StringComparison.Ordinal));
            var freshInstall = published with { Identity = published.Identity with { Operation = GameInstallOperation.Install, SourceVersion = null } };
            check("Fresh installation shows target version without unknown source", new BackgroundTaskRow(freshInstall).VersionText == "未安装 → 6.0.0");
            check("Background task exposes operation and progress",
                viewModel.Tasks[0].OperationText == "游戏更新"
                && viewModel.Tasks[0].Progress == 42
                && viewModel.Tasks[0].CanPause
                && viewModel.Tasks[0].CanCancel);
            await viewModel.ControlTaskAsync(viewModel.Tasks[0], "pause");
            check("Background task control reaches coordinator controller",
                viewModel.StatusText.Contains("暂停", StringComparison.Ordinal));

            lease.SetState(CoordinatedTaskState.Paused, "已暂停。", 42);
            viewModel.RefreshTasks();
            check("Paused task exposes continue action", viewModel.Tasks[0].CanResume && viewModel.Tasks[0].CanCancel);
            await viewModel.ControlTaskAsync(viewModel.Tasks[0], "continue");
            check("Continue task control reaches coordinator controller",
                viewModel.StatusText.Contains("继续", StringComparison.Ordinal));

            viewModel.AutoOpen = true;
            check("Background tasks auto-open setting persists", data.GetBackgroundTasksAutoOpen());
            using var hostProcess = Process.GetCurrentProcess();
            runningGames.Registry.Add(new RunningGameInfo(
                new GameBiz("zzz_cn"), hostProcess.Id, hostProcess.ProcessName,
                hostProcess.StartTime.ToUniversalTime().Ticks, hostProcess.MainModule?.FileName, "绝区零"));
            viewModel.RefreshRunningGames();
            check("Background task page lists running games", viewModel.RunningGames.Count == 1
                && viewModel.RunningGames[0].DisplayName.Contains("绝区零", StringComparison.Ordinal));
            check("Background task page explains path exclusivity",
                viewModel.ExclusiveNoteText.Contains("一个任务写入", StringComparison.Ordinal));
        }
        finally
        {
            viewModel.Dispose();
            runningGames.Dispose();
            lease.Dispose();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class EmptyProcessSource : IRunningGameProcessSource
    {
        public IReadOnlyList<Process> EnumerateGameProcesses() => Array.Empty<Process>();
    }

    private sealed class EmptyForegroundSource : IForegroundWindowSource
    {
        public int GetForegroundProcessId() => 0;
        public nint GetForegroundWindowHandle() => 0;
    }
}
