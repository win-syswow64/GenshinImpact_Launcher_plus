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
    private readonly GachaMetadataService _metadata;
    private readonly Service.Runtime.CloudGameService? _cloudGames;
    private CancellationTokenSource? _operation;
    private string _status = "导入 UIGF 档案，或粘贴官方记录链接同步。";
    private string _link = "";
    private string _summary = "";
    private string _metricsSummary = "";
    private bool _busy;
    private readonly string _installPath;
    private System.Collections.Generic.IReadOnlyList<GachaRow> _rows = Array.Empty<GachaRow>();
    private GachaPoolOption? _selectedPool;
    public ObservableCollection<GachaPoolOption> Pools { get; } = new();
    public GachaPoolOption? SelectedPool
    {
        get => _selectedPool;
        set { if (SetProperty(ref _selectedPool, value)) ApplyGachaFilters(); }
    }

    public GameBiz Biz { get; }
    public string ContextLabel { get; }
    public bool SupportsCloud => CloudGameLauncher.IsSupported(Biz);
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Link { get => _link; set => SetProperty(ref _link, value); }
    public string TimeSummary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string MetricsSummary { get => _metricsSummary; private set => SetProperty(ref _metricsSummary, value); }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    public ObservableCollection<GachaPlusRecordRow> Records { get; } = new();
    public ObservableCollection<GachaPlusStatisticRow> Statistics { get; } = new();
    public ObservableCollection<PlaySession> Sessions { get; } = new();
    public ObservableCollection<PlayTimeDailyStat> DailyStats { get; } = new();
    public ObservableCollection<PlayTimeChartPoint> ChartPoints { get; } = new();
    public ICommand ImportCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand ExportExcelCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ExportTimeCommand { get; }
    public ICommand ReadCacheCommand { get; }
    public ICommand StartCloudCommand { get; }
    public ICommand DownloadCloudCommand { get; }

    public LibraryPageViewModel(
        GameBiz biz,
        string label,
        string installPath,
        GachaArchiveService archive,
        PlayTimeService playtime,
        GachaMetadataService? metadata = null,
        Service.Runtime.CloudGameService? cloudGames = null)
    {
        Biz = biz;
        ContextLabel = label + " · " + biz.Value;
        _archive = archive;
        _playtime = playtime;
        _metadata = metadata ?? new GachaMetadataService();
        _cloudGames = cloudGames;
        _installPath = installPath;
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        ExportExcelCommand = new AsyncRelayCommand(ExportExcelAsync);
        SyncCommand = new AsyncRelayCommand(SyncAsync);
        RefreshCommand = new AsyncRelayCommand(() => RunAsync(async _ => { await RefreshAsync(); Status = "已刷新。"; }));
        CancelCommand = new RelayCommand(Cancel);
        ExportTimeCommand = new AsyncRelayCommand(ExportTimeAsync);
        ReadCacheCommand = new AsyncRelayCommand(ReadCacheAsync);
        StartCloudCommand = new AsyncRelayCommand(() => RunAsync(_ =>
        {
            if (_cloudGames != null)
            {
                var result = _cloudGames.Start(Biz, out var started);
                using (started)
                {
                    if (result.Started && started != null)
                    {
                        try { PlayTimeService.StartTracker(Biz, started); Status = result.Message; }
                        catch { Status = result.Message + "（时长跟踪进程未能启动）"; }
                    }
                    else
                    {
                        Status = result.Message;
                    }
                }
                return Task.CompletedTask;
            }
            using var process = CloudGameLauncher.Start(Biz);
            try { PlayTimeService.StartTracker(Biz, process); Status = "云游戏客户端已启动。"; }
            catch { Status = "云游戏客户端已启动，但时长跟踪进程未能启动。"; }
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

    public string GetItemDisplayName(GachaRow row) => _metadata.ResolveName(row) ?? row.Name;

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
        var rows = await Task.Run(() => _archive.Read(GachaGameIds.FromLauncherGame(Biz.Game), null));
        var sessions = await Task.Run(() => _playtime.Read().Where(x => x.GameBiz == Biz.Value).ToList());
        _rows = rows;
        string selectedPool = SelectedPool?.Id ?? "*";
        Pools.Clear();
        Pools.Add(new GachaPoolOption("*", "全部卡池"));
        foreach (var pool in rows.Select(x => GachaAnalyticsService.CanonicalPool(x.Game, x.Pool)).Distinct().OrderBy(x => x))
            Pools.Add(new GachaPoolOption(pool, GachaPlusNames.PoolName(GachaGameIds.FromLauncherGame(Biz.Game), pool)));
        _selectedPool = Pools.FirstOrDefault(x => x.Id == selectedPool) ?? Pools[0];
        OnPropertyChanged(nameof(SelectedPool));
        ApplyGachaFilters();
        Sessions.Clear(); DailyStats.Clear(); ChartPoints.Clear();
        foreach (var item in sessions) Sessions.Add(item);
        var now = DateTimeOffset.Now;
        var metrics = PlayTimeAnalytics.Calculate(sessions, now);
        foreach (var item in metrics.Daily) DailyStats.Add(item);
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date);
        foreach (var item in PlayTimeAnalytics.BuildChart(sessions, PlayTimeChartRange.Days, today)) ChartPoints.Add(item);
        TimeSummary = $"总计 {PlayTimeFormatting.Duration(metrics.Total)}    今日 {PlayTimeFormatting.Duration(metrics.Today)}    近 7 天 {PlayTimeFormatting.Duration(metrics.LastSevenDays)}";
        MetricsSummary = $"日均 {PlayTimeFormatting.Duration(metrics.AverageActiveDay)}    最高日 {PlayTimeFormatting.Duration(metrics.MaxDayDuration)}    最长会话 {PlayTimeFormatting.Duration(metrics.LongestSession)}    会话 {metrics.SessionCount} 次";
    }

    private void ApplyGachaFilters()
    {
        var rows = _rows.Where(x => SelectedPool is null or { IsAll: true } ||
            GachaAnalyticsService.CanonicalPool(x.Game, x.Pool) == SelectedPool.Id).ToList();
        Records.Clear(); Statistics.Clear();
        foreach (var row in rows.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id.Length).ThenByDescending(x => x.Id))
            Records.Add(new GachaPlusRecordRow(row, GetItemDisplayName(row)));
        foreach (var statistics in GachaAnalyticsService.Compute(rows))
            Statistics.Add(new GachaPlusStatisticRow(statistics));
    }

    private Task ImportAsync() => RunAsync(async ct =>
    {
        var dialog = new OpenFileDialog { Filter = "Gacha JSON (*.json)|*.json", Title = "导入抽卡档案" };
        if (dialog.ShowDialog() != true) return;
        string json = await File.ReadAllTextAsync(dialog.FileName, ct);
        int added = await Task.Run(() => _archive.ImportAny(json, GachaGameIds.FromLauncherGame(Biz.Game)), ct);
        await RefreshAsync();
        Status = $"导入完成，新增 {added} 条记录。";
    });

    private Task ExportAsync() => RunAsync(async ct =>
    {
        var dialog = new SaveFileDialog { Filter = "UIGF v4 (*.json)|*.json", FileName = "UIGF-" + DateTime.Now.ToString("yyyyMMdd") + ".json" };
        if (dialog.ShowDialog() != true) return;
        await Task.Run(() => _archive.ExportTo(dialog.FileName), ct);
        Status = "已导出全部账号的 UIGF v4.2 档案。";
    });

    private Task ExportExcelAsync() => RunAsync(async ct =>
    {
        var dialog = new SaveFileDialog { Filter = "Excel Workbook (*.xlsx)|*.xlsx", FileName = "Gacha-" + Biz.Value + "-" + DateTime.Now.ToString("yyyyMMdd") + ".xlsx" };
        if (dialog.ShowDialog() != true) return;
        await Task.Run(() => _archive.ExportExcelTo(dialog.FileName, GachaGameIds.FromLauncherGame(Biz.Game)), ct);
        Status = "已导出当前游戏的 Excel 抽卡明细。";
    });

    private Task SyncAsync() => RunAsync(async ct =>
    {
        string link = Link;
        try
        {
            var rows = await new GachaSyncService().FetchAsync(Biz, link, new Progress<string>(x => Status = x), ct);
            ct.ThrowIfCancellationRequested();
            int added = await Task.Run(() => _archive.Merge(rows), ct);
            await RefreshAsync();
            Status = $"同步完成，新增 {added} 条记录。";
        }
        finally { Link = ""; }
    });

    private Task ReadCacheAsync() => RunAsync(async ct =>
    {
        string link = await Task.Run(() => GachaCacheReader.FindAsync(Biz, _installPath, ct), ct);
        var rows = await new GachaSyncService().FetchAsync(Biz, link, new Progress<string>(x => Status = x), ct);
        ct.ThrowIfCancellationRequested();
        int added = await Task.Run(() => _archive.Merge(rows), ct);
        await RefreshAsync();
        Status = $"从游戏缓存同步完成，新增 {added} 条记录。";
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
