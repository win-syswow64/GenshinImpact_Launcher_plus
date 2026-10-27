using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record WishHistoryEntry(string Name, string? Icon, int Pulls, string Time, bool? IsUp, bool IsFirst, int Limit)
{
    public string Initial => Name.Length > 0 ? Name[..1] : "?";
    public string PullText => IsFirst ? "≥ " + Pulls : Pulls.ToString();
    public string UpText => IsUp switch { true => "UP", false => "非 UP", _ => "" };
    public string Tooltip => $"{Name} · {Time}\n本地记录内 {Pulls} 抽" + (IsFirst ? "（最早区间可能缺失历史记录）" : "");
    public GridLength BarWidth => new(Math.Clamp((double)Pulls / Limit, .03, 1), GridUnitType.Star);
    public GridLength EmptyWidth => new(1 - Math.Clamp((double)Pulls / Limit, .03, 1), GridUnitType.Star);
    public Brush BarBrush => new SolidColorBrush((double)Pulls / Limit < .7 ? Color.FromArgb(185, 30, 157, 116) : Color.FromArgb(165, 169, 85, 66));
}

public sealed record WishItemSummary(string Name, string? Icon, string Rank, int Count)
{
    public string Initial => Name.Length > 0 ? Name[..1] : "?";
    public string CountText => Count + " 次";
    public Brush RarityBrush => new SolidColorBrush(Rank == "5" ? Color.FromRgb(170, 117, 63) : Rank == "4" ? Color.FromRgb(123, 85, 162) : Color.FromRgb(63, 112, 158));
}

public sealed class WishPoolCard : ObservableObject
{
    private bool _showHighest = true, _isVisible = true;
    public string Pool { get; }
    public string Name { get; }
    public string Account { get; }
    public int Count { get; }
    public string Range { get; }
    public string Average { get; }
    public string HighestStat { get; }
    public string MiddleStat { get; }
    public string LowestStat { get; }
    public string HighestLabel { get; }
    public string MiddleLabel { get; }
    public string LowestLabel { get; }
    public bool HasLowestRank { get; }
    public string HighestTab { get; }
    public string MiddleTab { get; }
    public IReadOnlyList<WishHistoryEntry> HighestHistory { get; }
    public IReadOnlyList<WishHistoryEntry> MiddleHistory { get; }
    public WishHistoryEntry Pity { get; private set; }
    private readonly WishHistoryEntry _highestPity, _middlePity;
    public bool ShowHighest { get => _showHighest; set { if (SetProperty(ref _showHighest, value)) { Pity = value ? _highestPity : _middlePity; OnPropertyChanged(nameof(Pity)); OnPropertyChanged(nameof(History)); OnPropertyChanged(nameof(HasHistory)); OnPropertyChanged(nameof(ShowMiddle)); } } }
    public bool ShowMiddle { get => !ShowHighest; set { if (value) ShowHighest = false; } }
    public bool IsVisible { get => _isVisible; set => SetProperty(ref _isVisible, value); }
    public IReadOnlyList<WishHistoryEntry> History => ShowHighest ? HighestHistory : MiddleHistory;
    public bool HasHistory => History.Count > 0;

    public WishPoolCard(IReadOnlyList<GachaRow> rows, Func<GachaRow, string> name, Func<GachaRow, string?> icon)
    {
        var first = rows[0];
        Pool = first.Game + ":" + first.Uid + ":" + GachaAnalyticsService.CanonicalPool(first.Game, first.Pool);
        Name = GachaPlusNames.PoolName(first.Game, first.Pool);
        Account = "UID " + first.Uid;
        Count = rows.Count;
        Range = $"{rows.Min(x => x.Timestamp):yyyy/MM/dd HH:mm:ss} - {rows.Max(x => x.Timestamp):yyyy/MM/dd HH:mm:ss}";
        int top = first.Game == "nap" || first.Game == "hk4e_ugc" && first.Pool == "1000" ? 4 : 5, middle = top - 1;
        HasLowestRank = first.Game != "hk4e_ugc" || first.Pool != "1000";
        HighestTab = first.Game == "nap" ? "S 级" : top + "★";
        MiddleTab = first.Game == "nap" ? "A 级" : middle + "★";
        HighestLabel = HighestTab + " 统计"; MiddleLabel = MiddleTab + " 统计"; LowestLabel = (first.Game == "nap" ? "B 级" : (middle - 1) + "★") + " 统计";
        int limit = first.Game == "hk4e" && first.Pool == "302" || first.Game == "hkrpg" && first.Pool is "12" or "22" || first.Game == "nap" && first.Pool is "3" or "103" ? 80 : 90;
        HighestHistory = BuildHistory(rows, top, limit, name, icon, out var sinceHighest);
        MiddleHistory = BuildHistory(rows, middle, 10, name, icon, out var sinceMiddle);
        _highestPity = new("已垫", null, sinceHighest, "距离上一次 " + HighestTab, null, HighestHistory.Count == 0, limit);
        _middlePity = new("已垫", null, sinceMiddle, "距离上一次 " + MiddleTab, null, MiddleHistory.Count == 0, 10);
        Pity = _highestPity;
        string Stat(int rank) { int n = rows.Count(x => x.Rank == rank.ToString()); return $"{n} [{100d * n / Count:F2}%]"; }
        HighestStat = Stat(top); MiddleStat = Stat(middle); LowestStat = Stat(middle - 1);
        // Exclude the earliest interval: the official history may begin after its actual start.
        var complete = HighestHistory.Where(x => !x.IsFirst).ToList();
        Average = complete.Count == 0 ? "—" : complete.Average(x => x.Pulls).ToString("F2");
    }

    private static IReadOnlyList<WishHistoryEntry> BuildHistory(IReadOnlyList<GachaRow> rows, int rank, int limit,
        Func<GachaRow, string> name, Func<GachaRow, string?> icon, out int since)
    {
        var result = new List<WishHistoryEntry>();
        since = 0;
        foreach (var row in rows.OrderBy(x => x.Timestamp).ThenBy(x => long.TryParse(x.Id, out var n) ? n : 0))
        {
            since++;
            if (row.Rank != rank.ToString(CultureInfo.InvariantCulture)) continue;
            result.Add(new(name(row), icon(row), since, row.Time, GachaAnalyticsService.GetIsUp(row.Data), result.Count == 0, limit));
            since = 0;
        }
        result.Reverse();
        return result;
    }
}
