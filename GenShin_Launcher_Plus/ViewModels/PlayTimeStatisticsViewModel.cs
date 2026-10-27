using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record PlayTimeSummaryCard(string Title, string Value, string Detail);

public sealed class PlayTimeStatisticsViewModel : ObservableObject
{
    private readonly PlayTimeService _service;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeZoneInfo _zone;
    private readonly List<PlaySession> _sessions = new();
    private PlayTimeChartRange _range = PlayTimeChartRange.Days;
    private IReadOnlyList<PlayTimeChartPoint> _points = Array.Empty<PlayTimeChartPoint>();
    private string _rangeTotal = "总计 0h0m", _error = "";
    public PlayTimeStatisticsViewModel(GameBiz biz, PlayTimeService service, Func<DateTimeOffset>? clock = null, TimeZoneInfo? zone = null)
    { GameBiz = biz.Value; _service = service; _clock = clock ?? (() => DateTimeOffset.Now); _zone = zone ?? TimeZoneInfo.Local; Rebuild(); }
    public string GameBiz { get; }
    public ObservableCollection<PlayTimeSummaryCard> Summary { get; } = new();
    public ObservableCollection<TimePlusHeatmapWeek> HeatmapWeeks { get; } = new();
    public IReadOnlyList<PlayTimeChartPoint> ChartPoints { get => _points; private set => SetProperty(ref _points, value); }
    public string RangeTotal { get => _rangeTotal; private set => SetProperty(ref _rangeTotal, value); }
    public string ErrorText { get => _error; private set => SetProperty(ref _error, value); }
    public PlayTimeChartRange Range
    {
        get => _range;
        set
        {
            if (value is not (PlayTimeChartRange.Days or PlayTimeChartRange.Weeks or PlayTimeChartRange.Months) || !SetProperty(ref _range, value)) return;
            RebuildChart(); OnPropertyChanged(nameof(IsDays)); OnPropertyChanged(nameof(IsWeeks)); OnPropertyChanged(nameof(IsMonths));
        }
    }
    public bool IsDays { get => Range == PlayTimeChartRange.Days; set { if (value) Range = PlayTimeChartRange.Days; } }
    public bool IsWeeks { get => Range == PlayTimeChartRange.Weeks; set { if (value) Range = PlayTimeChartRange.Weeks; } }
    public bool IsMonths { get => Range == PlayTimeChartRange.Months; set { if (value) Range = PlayTimeChartRange.Months; } }
    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var rows = await Task.Run(() => _service.Read(), ct);
            ct.ThrowIfCancellationRequested();
            var now = _clock();
            _sessions.Clear();
            _sessions.AddRange(rows.Where(x => string.Equals(x.GameBiz, GameBiz, StringComparison.OrdinalIgnoreCase) && x.Started <= now)
                .Select(x => x.LastSeen > now ? x with { LastSeen = now } : x).Where(x => x.LastSeen > x.Started));
            ErrorText = ""; Rebuild();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ErrorText = "读取游戏时长失败：" + ex.Message; }
    }
    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock(), _zone).Date);
    private string LocalDate(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _zone).ToString("yyyy-MM-dd HH:mm");
    private void Rebuild()
    {
        var metrics = PlayTimeAnalytics.Calculate(_sessions, _clock(), _zone);
        var days = metrics.Daily.Where(x => x.Duration > TimeSpan.Zero).OrderBy(x => x.Date).ToList();
        int best = 0, current = 0; DateOnly? previous = null, start = null, bestStart = null, bestEnd = null;
        foreach (var day in days)
        {
            if (previous?.AddDays(1) == day.Date) current++; else { current = 1; start = day.Date; }
            if (current > best) { best = current; bestStart = start; bestEnd = day.Date; }
            previous = day.Date;
        }
        var longest = _sessions.OrderByDescending(x => x.LastSeen - x.Started).FirstOrDefault();
        var recent = _sessions.OrderByDescending(x => x.Started).FirstOrDefault();
        Summary.Clear();
        Summary.Add(new("总游戏时长", PlayTimeFormatting.Duration(metrics.Total), $"已启动 {_sessions.Count} 次"));
        Summary.Add(new("平均每天时长", PlayTimeFormatting.Duration(metrics.AverageActiveDay), $"已游玩 {days.Count} 天"));
        Summary.Add(new("最长连续天数", $"{best} 天", bestStart is null ? "" : $"{bestStart:yyyy/MM/dd} - {bestEnd:yyyy/MM/dd}"));
        Summary.Add(new("最长单次时长", PlayTimeFormatting.Duration(longest is null ? TimeSpan.Zero : longest.LastSeen - longest.Started), longest is null ? "" : LocalDate(longest.Started)));
        Summary.Add(new("最长单日时长", PlayTimeFormatting.Duration(metrics.MaxDayDuration), metrics.MaxDay?.ToString("yyyy-MM-dd") ?? ""));
        Summary.Add(new("上次启动", PlayTimeFormatting.Duration(recent is null ? TimeSpan.Zero : recent.LastSeen - recent.Started), recent is null ? "" : LocalDate(recent.Started)));
        var daily = PlayTimeAnalytics.BuildHeatmap(_sessions, Today, _zone).ToDictionary(x => x.Date);
        DateOnly first = daily.Keys.Min();
        HeatmapWeeks.Clear();
        for (int week = 0; week < 52; week++)
        {
            var weekStart = first.AddDays(week * 7);
            var cells = Enumerable.Range(0, 7).Select(i => new TimePlusHeatmapCell(weekStart.AddDays(i), daily.GetValueOrDefault(weekStart.AddDays(i)), weekStart.AddDays(i) > Today)).ToList();
            var weekEnd = weekStart.AddDays(6) > Today ? Today : weekStart.AddDays(6);
            var marker = weekStart.Day == 1 ? weekStart : weekStart.Month != weekEnd.Month ? weekEnd : (DateOnly?)null;
            HeatmapWeeks.Add(new(weekStart, cells, marker is null ? "" : marker.Value.Month + "月"));
        }
        RebuildChart();
    }
    private void RebuildChart()
    {
        ChartPoints = PlayTimeAnalytics.BuildChart(_sessions, Range, Today, _zone);
        RangeTotal = "总计 " + PlayTimeFormatting.Duration(ChartPoints.Aggregate(TimeSpan.Zero, (total, point) => total + point.Duration));
    }
}
