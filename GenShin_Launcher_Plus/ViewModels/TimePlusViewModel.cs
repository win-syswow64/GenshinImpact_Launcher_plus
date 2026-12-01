using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed record TimePlusGameOption(string Id, string DisplayName)
{
    public bool IsAll => Id == "*";
}

public sealed record TimePlusManualGameOption(string Id, string DisplayName);

public sealed record TimePlusGranularityOption(PlayTimeChartRange Range, string Id, string DisplayName);

public sealed class TimePlusChartRow
{
    public TimePlusChartRow(PlayTimeChartPoint point, double maximumMinutes)
    {
        Point = point;
        BarPercent = point.Minutes <= 0 ? 0 : Math.Max(4, point.Minutes / maximumMinutes * 100);
        BarHeight = point.Minutes <= 0 ? 3 : Math.Max(6, 88 * point.Minutes / maximumMinutes);
    }

    public PlayTimeChartPoint Point { get; }
    public string Label => Point.Label;
    public string DurationText => TimePlusViewModel.FormatDuration(Point.Duration);
    public double BarPercent { get; }
    public double BarHeight { get; }
    public string RangeText => Point.Start == Point.End
        ? Point.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : $"{Point.Start:yyyy-MM-dd} → {Point.End:yyyy-MM-dd}";
}

public sealed class TimePlusHeatmapCell
{
    public TimePlusHeatmapCell(DateOnly date, PlayTimeDailyStat? stat, bool isFuture)
    {
        Date = date;
        Duration = stat?.Duration ?? TimeSpan.Zero;
        SessionCount = stat?.SessionCount ?? 0;
        IsFuture = isFuture;
    }

    public DateOnly Date { get; }
    public TimeSpan Duration { get; }
    public int SessionCount { get; }
    public bool IsFuture { get; }
    public int Level => IsFuture || Duration <= TimeSpan.Zero ? 0 : Duration.TotalMinutes switch
    {
        < 30 => 1,
        < 60 => 2,
        < 120 => 3,
        _ => 4,
    };
    public double Opacity => IsFuture ? 0.03 : Level == 0 ? 0.18 : 0.2 + Level * 0.18;
    public string Tooltip => IsFuture
        ? "尚未到达"
        : $"{Date:yyyy-MM-dd} · {TimePlusViewModel.FormatDuration(Duration)} · {SessionCount} 次会话";
}

public sealed class TimePlusHeatmapWeek
{
    private readonly string? _label;
    public TimePlusHeatmapWeek(DateOnly start, IReadOnlyList<TimePlusHeatmapCell> cells, string? label = null)
    {
        Start = start;
        Cells = cells;
        _label = label;
    }

    public DateOnly Start { get; }
    public string Label => _label ?? (Start.Day <= 7 ? Start.ToString("MM月", CultureInfo.InvariantCulture) : string.Empty);
    public IReadOnlyList<TimePlusHeatmapCell> Cells { get; }
}

public sealed class TimePlusSessionRow
{
    public TimePlusSessionRow(PlaySession session)
    {
        Session = session;
    }

    public PlaySession Session { get; }
    public string Game => TimePlusViewModel.GameDisplayName(new GameBiz(Session.GameBiz));
    public string StartedText => Session.Started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string EndedText => Session.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string DurationText => TimePlusViewModel.FormatDuration(Session.LastSeen - Session.Started);
    public string StateText => Session.Completed ? "已完成" : "未正常结束";
}

/// <summary>时长日历、热力图与历史记录修正页面。</summary>
public sealed class TimePlusViewModel : ObservableObject
{
    private readonly Func<GameBiz> _activeBiz;
    private readonly PlayTimeService _playtime;
    private readonly List<PlaySession> _allSessions = new();
    private CancellationTokenSource? _operation;
    private TimePlusGameOption? _selectedGame;
    private TimePlusManualGameOption? _selectedManualGame;
    private TimePlusGranularityOption _selectedGranularity;
    private string _importPath = string.Empty;
    private string _manualDateText = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private string _manualMinutesText = "60";
    private bool _isBusy;
    private string _statusText = "正在读取本地时长记录。";
    private string _errorText = string.Empty;
    private string _summaryText = "暂无时长记录";
    private string _rangeTotalText = "区间合计：暂无数据";
    private string _averageText = "日均：暂无数据";
    private string _busiestDayText = "最高活跃日：暂无数据";
    private string _sessionCountText = "0 次会话";

    public TimePlusViewModel(Func<GameBiz> activeBiz, PlayTimeService playtime)
    {
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));
        _playtime = playtime ?? throw new ArgumentNullException(nameof(playtime));

        Granularities = new[]
        {
            new TimePlusGranularityOption(PlayTimeChartRange.All, "all", "All"),
            new TimePlusGranularityOption(PlayTimeChartRange.Banners, "banners", "卡池"),
            new TimePlusGranularityOption(PlayTimeChartRange.Versions, "versions", "版本"),
        };
        _selectedGranularity = Granularities[0];
        RebuildGameOptions();
        RebuildManualGameOptions();

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        GenerateCommand = new AsyncRelayCommand(GenerateAsync);
        BrowseImportCommand = new RelayCommand(BrowseImport);
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        AddManualCommand = new AsyncRelayCommand(AddManualSessionAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        CancelCommand = new RelayCommand(Cancel);
    }

    public string Title => "时长日历";
    public string Description => "按日、周、月或年查看游戏时长趋势，并用热力图定位活跃日期。";
    public string ScopeText => "数据来自启动器自动记录的本地会话；导入和手工补录只会写入本地时长目录，不会上传。";
    public string ImportHint => "支持启动器导出的 JSON，也支持包含 GameBiz、Started、LastSeen 列的 CSV。";

    public IReadOnlyList<TimePlusGranularityOption> Granularities { get; }
    public ObservableCollection<TimePlusGameOption> Games { get; } = new();
    public ObservableCollection<TimePlusManualGameOption> ManualGames { get; } = new();
    public ObservableCollection<TimePlusChartRow> ChartRows { get; } = new();
    public ObservableCollection<TimePlusHeatmapWeek> HeatmapWeeks { get; } = new();
    public ObservableCollection<TimePlusSessionRow> Sessions { get; } = new();

    public TimePlusGameOption? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!SetProperty(ref _selectedGame, value)) return;
            ApplyView();
        }
    }

    public TimePlusManualGameOption? SelectedManualGame
    {
        get => _selectedManualGame;
        set => SetProperty(ref _selectedManualGame, value);
    }

    public TimePlusGranularityOption SelectedGranularity
    {
        get => _selectedGranularity;
        set
        {
            if (value is null || !SetProperty(ref _selectedGranularity, value)) return;
            ApplyView();
        }
    }

    public string ImportPath
    {
        get => _importPath;
        set => SetProperty(ref _importPath, value);
    }

    public string ManualDateText
    {
        get => _manualDateText;
        set => SetProperty(ref _manualDateText, value);
    }

    public string ManualMinutesText
    {
        get => _manualMinutesText;
        set => SetProperty(ref _manualMinutesText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsIdle => !IsBusy;
    public bool HasData => Sessions.Count > 0;
    public bool HasChart => ChartRows.Any(x => x.Point.Duration > TimeSpan.Zero);
    public bool HasHeatmap => HeatmapWeeks.Count > 0;
    public string ChartPointCountText => $"{ChartRows.Count} 个数据点";
    public string SummaryText { get => _summaryText; private set => SetProperty(ref _summaryText, value); }
    public string RangeTotalText { get => _rangeTotalText; private set => SetProperty(ref _rangeTotalText, value); }
    public string AverageText { get => _averageText; private set => SetProperty(ref _averageText, value); }
    public string BusiestDayText { get => _busiestDayText; private set => SetProperty(ref _busiestDayText, value); }
    public string SessionCountText { get => _sessionCountText; private set => SetProperty(ref _sessionCountText, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }

    public ICommand? BackCommand { get; set; }
    public ICommand RefreshCommand { get; }
    public ICommand GenerateCommand { get; }
    public ICommand BrowseImportCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand AddManualCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand CancelCommand { get; }

    internal void SelectGame(string game) => SelectedGame = Games.FirstOrDefault(x => x.Id == game) ?? Games[0];

    public async Task LoadAsync()
    {
        await RunAsync(async ct =>
        {
            await ReloadCoreAsync(ct);
            StatusText = _allSessions.Count == 0
                ? "暂无本地时长记录，可先启动游戏或导入历史文件。"
                : $"已读取 {_allSessions.Count} 条本地时长记录。";
        });
    }

    public async Task GenerateAsync()
    {
        await RunAsync(_ =>
        {
            ApplyView();
            StatusText = "已按当前游戏和时间粒度重新生成日历。";
            return Task.CompletedTask;
        });
    }

    public async Task ImportAsync()
    {
        await RunAsync(async ct =>
        {
            if (string.IsNullOrWhiteSpace(ImportPath)) throw new InvalidDataException("请先选择要导入的时长文件。");
            int added = await Task.Run(() => _playtime.ImportFrom(ImportPath), ct);
            await ReloadCoreAsync(ct);
            StatusText = $"导入完成，新增 {added} 条时长记录。";
        });
    }

    public async Task AddManualSessionAsync()
    {
        await RunAsync(async ct =>
        {
            if (SelectedManualGame is null) throw new InvalidDataException("请选择手工补录对应的游戏。");
            if (!DateTime.TryParse(ManualDateText.Trim(), CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime local))
                throw new InvalidDataException("开始时间格式应为 yyyy-MM-dd HH:mm。");
            if (!double.TryParse(ManualMinutesText.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double minutes) || minutes <= 0)
                throw new InvalidDataException("时长分钟数必须是正数。");
            DateTimeOffset started = new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(local));
            int added = await Task.Run(() => _playtime.AddManualSession(new GameBiz(SelectedManualGame.Id), started, TimeSpan.FromMinutes(minutes)), ct);
            await ReloadCoreAsync(ct);
            ManualDateText = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            StatusText = added == 0 ? "这条手工记录已存在。" : "手工时长已保存。";
        });
    }

    public async Task ExportAsync()
    {
        await RunAsync(async ct =>
        {
            var dialog = new SaveFileDialog
            {
                Filter = "JSON (*.json)|*.json",
                FileName = "PlayTime-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json",
            };
            if (dialog.ShowDialog() != true) return;
            var sessions = FilterSessions().ToList();
            await Task.Run(() => _playtime.ExportTo(dialog.FileName, sessions), ct);
            StatusText = $"已导出 {sessions.Count} 条当前筛选范围内的时长记录。";
        });
    }

    public void Cancel() => _operation?.Cancel();

    internal static string FormatDuration(TimeSpan duration)
    {
        return PlayTimeFormatting.Duration(duration);
    }

    internal static string GameDisplayName(GameBiz biz)
    {
        string game = GameProfiles.FindById(biz.Game)?.DisplayName ?? biz.Game;
        string server = biz.Server switch
        {
            "cn" => "国服",
            "global" => "国际服",
            "bilibili" => "B服",
            "os" => "美服",
            "jp" => "日服",
            "kr" => "韩服",
            "asia" => "亚服",
            _ => biz.Server,
        };
        return string.IsNullOrWhiteSpace(server) ? game : $"{game} · {server}";
    }

    private async Task ReloadCoreAsync(CancellationToken ct)
    {
        var sessions = await Task.Run(() => _playtime.Read(), ct);
        _allSessions.Clear();
        _allSessions.AddRange(sessions);
        RebuildGameOptions();
        ApplyView();
    }

    private void RebuildGameOptions()
    {
        string previous = SelectedGame?.Id ?? "*";
        Games.Clear();
        Games.Add(new TimePlusGameOption("*", "全部游戏"));
        foreach (var profile in GameProfiles.All)
            Games.Add(new TimePlusGameOption(profile.Id, profile.DisplayName));
        SelectedGame = Games.FirstOrDefault(x => x.Id == previous) ?? Games[0];
    }

    private void RebuildManualGameOptions()
    {
        string active = _activeBiz().Value;
        ManualGames.Clear();
        foreach (var profile in GameProfiles.All)
            foreach (var biz in profile.GetSupportedServers())
                ManualGames.Add(new TimePlusManualGameOption(biz.Value, GameDisplayName(biz)));
        SelectedManualGame = ManualGames.FirstOrDefault(x => x.Id == active) ?? ManualGames[0];
    }

    private IEnumerable<PlaySession> FilterSessions()
        => _allSessions.Where(x => SelectedGame is null || SelectedGame.IsAll || new GameBiz(x.GameBiz).Game == SelectedGame.Id);

    private void ApplyView()
    {
        var filtered = FilterSessions().ToList();
        var now = DateTimeOffset.Now;
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date);
        var metrics = PlayTimeAnalytics.Calculate(filtered, now);
        var points = PlayTimeAnalytics.BuildChart(filtered, SelectedGranularity.Range, today);

        ChartRows.Clear();
        double maximum = Math.Max(1, points.Max(x => x.Minutes));
        foreach (var point in points) ChartRows.Add(new TimePlusChartRow(point, maximum));

        HeatmapWeeks.Clear();
        var heatmap = PlayTimeAnalytics.BuildHeatmap(filtered, today).ToDictionary(x => x.Date);
        if (heatmap.Count > 0)
        {
            DateOnly first = heatmap.Keys.Min();
            int weekCount = (heatmap.Count + 6) / 7;
            for (int week = 0; week < weekCount; week++)
            {
                DateOnly start = first.AddDays(week * 7);
                var cells = new List<TimePlusHeatmapCell>(7);
                for (int day = 0; day < 7; day++)
                {
                    DateOnly date = start.AddDays(day);
                    cells.Add(new TimePlusHeatmapCell(date, heatmap.GetValueOrDefault(date), date > today));
                }
                HeatmapWeeks.Add(new TimePlusHeatmapWeek(start, cells));
            }
        }

        Sessions.Clear();
        foreach (var session in filtered.OrderByDescending(x => x.Started)) Sessions.Add(new TimePlusSessionRow(session));

        SummaryText = $"总计 {FormatDuration(metrics.Total)} · 今日 {FormatDuration(metrics.Today)} · 近 7 天 {FormatDuration(metrics.LastSevenDays)}";
        RangeTotalText = $"当前 {SelectedGranularity.DisplayName}视图合计：{FormatDuration(points.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration))}";
        AverageText = $"活跃日均：{FormatDuration(metrics.AverageActiveDay)}";
        BusiestDayText = metrics.MaxDay is null
            ? "最高活跃日：暂无数据"
            : $"最高活跃日：{metrics.MaxDay:yyyy-MM-dd} · {FormatDuration(metrics.MaxDayDuration)}";
        SessionCountText = $"{metrics.SessionCount} 次会话 · 最长 {FormatDuration(metrics.LongestSession)}";
        OnPropertyChanged(nameof(HasData));
        OnPropertyChanged(nameof(HasChart));
        OnPropertyChanged(nameof(HasHeatmap));
        OnPropertyChanged(nameof(ChartPointCountText));
    }

    private void BrowseImport()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "时长文件 (*.json;*.csv)|*.json;*.csv|JSON (*.json)|*.json|CSV (*.csv)|*.csv",
            Title = "选择时长记录文件",
        };
        if (dialog.ShowDialog() == true) ImportPath = dialog.FileName;
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        ErrorText = string.Empty;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { StatusText = "操作已取消。"; }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
            StatusText = "操作失败，请检查输入后重试。";
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }
}
