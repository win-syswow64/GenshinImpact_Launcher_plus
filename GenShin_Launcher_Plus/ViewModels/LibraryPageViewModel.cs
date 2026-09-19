using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class LibraryPageViewModel : ObservableObject
{
    private readonly GachaArchiveService _archive;
    private readonly PlayTimeService _playtime;
    private CancellationTokenSource? _operation;
    private string _status = "导入 UIGF v4 档案，或粘贴官方记录链接同步。";
    private string _link = "";
    private string _summary = "";
    private bool _busy;
    public GameBiz Biz { get; }
    public string ContextLabel { get; }
    public bool SupportsCloud => CloudGameLauncher.IsSupported(Biz);
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Link { get => _link; set => SetProperty(ref _link, value); }
    public string TimeSummary { get => _summary; private set => SetProperty(ref _summary, value); }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    public ObservableCollection<GachaRow> Records { get; } = new();
    public ObservableCollection<GachaStatistics> Statistics { get; } = new();
    public ObservableCollection<PlaySession> Sessions { get; } = new();
    public ICommand ImportCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ExportTimeCommand { get; }
    public ICommand ReadCacheCommand { get; }
    public ICommand StartCloudCommand { get; }
    public ICommand DownloadCloudCommand { get; }
    private readonly string _installPath;

    public LibraryPageViewModel(GameBiz biz, string label, string installPath, GachaArchiveService archive, PlayTimeService playtime)
    {
        Biz = biz; ContextLabel = label + " · " + biz.Value;
        _archive = archive; _playtime = playtime;
        _installPath = installPath;
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        SyncCommand = new AsyncRelayCommand(SyncAsync);
        RefreshCommand = new AsyncRelayCommand(() => RunAsync(async _ => { await RefreshAsync(); Status = "已刷新。"; }));
        CancelCommand = new RelayCommand(Cancel);
        ExportTimeCommand = new AsyncRelayCommand(ExportTimeAsync);
        ReadCacheCommand = new AsyncRelayCommand(ReadCacheAsync);
        StartCloudCommand = new AsyncRelayCommand(() => RunAsync(_ =>
        {
            using var process = CloudGameLauncher.Start(Biz);
            try { PlayTimeService.StartTracker(Biz, process); Status = "云游戏客户端已启动。"; }
            catch { Status = "云游戏客户端已启动，但时长记录进程未能启动。"; }
            return Task.CompletedTask;
        }));
        DownloadCloudCommand = new AsyncRelayCommand(() => RunAsync(_ =>
        {
            using var browser = Process.Start(new ProcessStartInfo(CloudGameLauncher.GetDownloadUrl(Biz)) { UseShellExecute = true });
            Status = "已打开云游戏官网。";
            return Task.CompletedTask;
        }));
    }

    public Task LoadAsync() => RunAsync(async _ => await RefreshAsync());
    public void Cancel() => _operation?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        IsBusy = true;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { Status = "操作已取消。"; }
        catch (Exception ex) { Status = "操作失败：" + ex.Message; }
        finally { _operation = null; IsBusy = false; }
    }

    private async Task RefreshAsync()
    {
        var rows = await Task.Run(() => _archive.Read());
        var sessions = await Task.Run(() => _playtime.Read().Where(x => x.GameBiz == Biz.Value).ToList());
        Records.Clear(); Statistics.Clear(); Sessions.Clear();
        foreach (var row in rows.OrderByDescending(x => x.Time).ThenByDescending(x => x.Id.Length).ThenByDescending(x => x.Id)) Records.Add(row);
        foreach (var item in GachaArchiveService.Statistics(rows)) Statistics.Add(item);
        foreach (var item in sessions) Sessions.Add(item);
        var now = DateTimeOffset.Now;
        var today = new DateTimeOffset(now.Date, now.Offset);
        TimeSummary = $"总计 {PlayTimeService.Between(sessions, DateTimeOffset.MinValue, now).TotalHours:F1} 小时" +
            $"    今日 {PlayTimeService.Between(sessions, today, now).TotalMinutes:F0} 分钟" +
            $"    近 7 天 {PlayTimeService.Between(sessions, today.AddDays(-6), now).TotalHours:F1} 小时";
    }

    private Task ImportAsync() => RunAsync(async ct =>
    {
        var dialog = new OpenFileDialog { Filter = "UIGF v4 (*.json)|*.json", Title = "导入抽卡档案" };
        if (dialog.ShowDialog() != true) return;
        string json = await File.ReadAllTextAsync(dialog.FileName, ct);
        int added = await Task.Run(() => _archive.Import(json), ct);
        await RefreshAsync(); Status = $"导入完成，新增 {added} 条记录。";
    });

    private Task ExportAsync() => RunAsync(async ct =>
    {
        var dialog = new SaveFileDialog { Filter = "UIGF v4 (*.json)|*.json", FileName = "UIGF-" + DateTime.Now.ToString("yyyyMMdd") + ".json" };
        if (dialog.ShowDialog() != true) return;
        await Task.Run(() => _archive.ExportTo(dialog.FileName), ct);
        Status = "已导出全部账号的 UIGF v4.2 档案。";
    });

    private Task SyncAsync() => RunAsync(async ct =>
    {
        string link = Link;
        try
        {
            var rows = await new GachaSyncService().FetchAsync(Biz, link, new Progress<string>(x => Status = x), ct);
            ct.ThrowIfCancellationRequested();
            int added = await Task.Run(() => _archive.Merge(rows), ct);
            await RefreshAsync(); Status = $"同步完成，新增 {added} 条记录。服务器已过期的记录需要从旧档案导入。";
        }
        finally { Link = ""; }
    });

    private Task ReadCacheAsync() => RunAsync(async ct =>
    {
        string link = await Task.Run(() => GachaCacheReader.FindAsync(Biz, _installPath, ct), ct);
        var rows = await new GachaSyncService().FetchAsync(Biz, link, new Progress<string>(x => Status = x), ct);
        ct.ThrowIfCancellationRequested();
        int added = await Task.Run(() => _archive.Merge(rows), ct);
        await RefreshAsync(); Status = $"从游戏缓存同步完成，新增 {added} 条记录。";
    });

    private Task ExportTimeAsync() => RunAsync(async ct =>
    {
        var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "PlayTime-" + Biz.Value + ".json" };
        if (dialog.ShowDialog() != true) return;
        var sessions = Sessions.ToArray();
        await Task.Run(() => AtomicJsonFile.Write(dialog.FileName, sessions), ct);
        Status = "已导出当前区服的时长记录。";
    });
}
