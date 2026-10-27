using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

internal static class NoticesTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-notices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var items = new List<GameNewsItem>
            {
                new() { Title = "版本更新公告", Link = "https://example.com/announce", Date = "2026-10-01", Category = "公告" },
                new() { Title = "限时活动开启", Link = "https://example.com/activity", Date = "2026-09-30", Category = "活动" },
                new() { Title = "版本资讯", Link = "https://example.com/info", Date = "2026-09-29", Category = "资讯" },
            };
            var readState = new GameNoticeReadStateService(Path.Combine(root, "read.json"));
            var opened = new List<string>();
            var vm = new NoticesPageViewModel(
                () => new GameBiz("genshin_cn"),
                (_, _) => Task.FromResult<IReadOnlyList<GameNewsItem>>(items),
                readState,
                _ => true,
                (_, _) => { },
                link => opened.Add(link));

            await vm.RefreshAsync();
            check("Notices page loads official content", vm.Items.Count == 3 && vm.HasUnread && vm.UnreadText == "未读 3 条");
            vm.Cancel();
            vm.Cancel();
            await vm.RefreshAsync();
            check("Completed notice refresh can be unloaded and reopened", vm.Items.Count == 3 && !vm.IsBusy);
            var pending = new TaskCompletionSource<IReadOnlyList<GameNewsItem>>();
            var cancelled = new NoticesPageViewModel(() => new GameBiz("genshin_cn"), (_, _) => pending.Task, readState);
            var refreshing = cancelled.RefreshAsync();
            cancelled.Cancel();
            pending.SetResult(items);
            await refreshing;
            cancelled.Cancel();
            check("Unloading a pending notice refresh discards its result", !cancelled.IsBusy && cancelled.Items.Count == 0);
            vm.SelectedCategory = vm.Categories[2];
            check("Notices page filters by category", vm.Items.Count == 1 && vm.Items[0].Category == "公告");
            vm.UnreadOnly = true;
            vm.OpenNoticeCommand.Execute(vm.Items[0]);
            check("Opening a notice marks only that item read", opened.Count == 1 && vm.UnreadText == "未读 2 条");
            check("Read markers persist without article URLs", File.Exists(readState.StoragePath) &&
                !File.ReadAllText(readState.StoragePath).Contains("example.com", StringComparison.Ordinal));

            vm.MarkAllReadCommand.Execute(null);
            check("Notices page marks all loaded items read", !vm.HasUnread && vm.UnreadText == "未读 0 条");
            var reloaded = new GameNoticeReadStateService(readState.StoragePath);
            check("Notice read state reloads from local storage",
                reloaded.IsRead("genshin_cn", items[0]) && reloaded.IsRead("genshin_cn", items[2]));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
