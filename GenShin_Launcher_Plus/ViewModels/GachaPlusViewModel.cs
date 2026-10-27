using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

public sealed record GachaAccountOption(string Game, string Uid, string DisplayName)
{
    public bool IsAll => string.IsNullOrWhiteSpace(Game) || string.IsNullOrWhiteSpace(Uid);
    public string Key => IsAll ? "*" : Game + ":" + Uid;
    public string ShortName => IsAll ? "全部账号" : Uid;
}

public sealed record GachaPoolOption(string Id, string DisplayName)
{
    public bool IsAll => Id == "*";
}

public sealed record GachaRangeOption(string Id, string DisplayName, int? Days);

public static class GachaPlusNames
{
    public static string GameName(string game) => game switch
    {
        "hk4e" => "原神",
        "hkrpg" => "崩坏：星穹铁道",
        "nap" => "绝区零",
        "hk4e_ugc" => "千星奇域",
        _ => game,
    };

    public static string PoolName(string game, string pool)
    {
        string canonical = GachaAnalyticsService.CanonicalPool(game, pool);
        return (game, canonical) switch
        {
            ("hk4e", "100") => "新手祈愿",
            ("hk4e", "200") => "常驻祈愿",
            ("hk4e", "301") => "角色活动祈愿",
            ("hk4e", "302") => "武器活动祈愿",
            ("hk4e", "500") => "集录祈愿",
            ("hkrpg", "1") => "常驻跃迁",
            ("hkrpg", "2") => "新手跃迁",
            ("hkrpg", "11") => "角色活动跃迁",
            ("hkrpg", "12") => "光锥活动跃迁",
            ("hkrpg", "21") => "角色联动跃迁",
            ("hkrpg", "22") => "光锥联动跃迁",
            ("nap", "1") => "常驻调频",
            ("nap", "2") or ("nap", "102") => "独家调频",
            ("nap", "3") or ("nap", "103") => "音擎调频",
            ("nap", "5") => "邦布调频",
            ("hk4e_ugc", "1000") => "千星奇域常驻",
            ("hk4e_ugc", "2000") => "千星奇域活动",
            _ => "卡池 " + canonical,
        };
    }

    public static string RankName(string game, string rank)
        => game == "nap" ? rank switch { "4" => "S", "3" => "A", _ => rank } : rank + " 星";
}

public sealed class GachaPlusRecordRow
{
    private readonly string _itemName;

    public GachaPlusRecordRow(GachaRow row, string itemName)
    {
        Row = row;
        _itemName = itemName;
    }

    public GachaRow Row { get; }
    public string GameName => GachaPlusNames.GameName(Row.Game);
    public string Game => Row.Game;
    public string Uid => Row.Uid;
    public string Pool => Row.Pool;
    public string PoolName => GachaPlusNames.PoolName(Row.Game, Row.Pool);
    public string ItemName => _itemName;
    public string Rank => GachaPlusNames.RankName(Row.Game, Row.Rank);
    public string Time => Row.Time;
    public string RecordId => Row.Id;
    public string UpText => GachaAnalyticsService.GetIsUp(Row.Data) switch
    {
        true => "UP",
        false => "非 UP",
        _ => "未知",
    };
}

public sealed class GachaPlusStatisticRow
{
    public GachaPlusStatisticRow(GachaPoolStatistics statistics)
    {
        Statistics = statistics;
    }

    public GachaPoolStatistics Statistics { get; }
    public string GameName => GachaPlusNames.GameName(Statistics.Game);
    public string Uid => Statistics.Uid;
    public string PoolName => GachaPlusNames.PoolName(Statistics.Game, Statistics.Pool);
    public int Count => Statistics.Count;
    public int HighestRankCount => Statistics.HighestRankCount;
    public int SinceLastHighest => Statistics.SinceLastHighest;
    public string UpText => Statistics.UnknownUpCount > 0
        ? $"{Statistics.UpCount} UP / {Statistics.NonUpCount} 非 UP / {Statistics.UnknownUpCount} 未知"
        : $"{Statistics.UpCount} UP / {Statistics.NonUpCount} 非 UP";
    public string HistoryText => Statistics.MissingHistory ? "缺少历史卡池数据" : "历史卡池完整";
    public string RangeText => Statistics.Start is null
        ? "—"
        : $"{Statistics.Start:yyyy-MM-dd} ～ {Statistics.End:yyyy-MM-dd}";
}

/// <summary>UP analysis and local gacha archive maintenance.</summary>
public sealed partial class GachaPlusViewModel : ObservableObject
{
    private readonly Func<GameBiz> _activeBiz;
    private readonly GachaArchiveService _archive;
    private readonly GachaMetadataService _metadata;
    private readonly List<GachaRow> _allRows = new();
    private CancellationTokenSource? _operation;
    private GachaAccountOption? _selectedAccount;
    private GachaPoolOption? _selectedPool;
    private GachaRangeOption _selectedRange;
    private GachaPlusRecordRow? _selectedRecord;
    private string _revisionTime = string.Empty;
    private string _revisionPool = string.Empty;
    private string _statusText = "读取本地抽卡档案后开始分析。";
    private string _errorText = string.Empty;
    private string _analysisSummary = "暂无分析结果。";
    private string _currentPitySummary = "当前保底：暂无可分析记录。";
    private string _upSummary = "UP 统计：暂无可分析记录。";
    private bool _isBusy;

    public GachaPlusViewModel(
        Func<GameBiz> activeBiz,
        GachaArchiveService archive,
        GachaMetadataService metadata,
        Func<string>? installPath = null, bool restrictToActiveGame = false)
    {
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        InitializeDashboard(installPath, restrictToActiveGame);

        Ranges = new[]
        {
            new GachaRangeOption("all", "全部记录", null),
            new GachaRangeOption("banner", "最近卡池（21 天）", 21),
            new GachaRangeOption("version", "最近版本（42 天）", 42),
        };
        _selectedRange = Ranges[0];
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        AnalyzeCommand = new RelayCommand(Analyze);
        ImportLegacyCommand = new AsyncRelayCommand(ImportLegacyAsync);
        ExportExcelCommand = new AsyncRelayCommand(ExportExcelAsync);
        ReviseCommand = new AsyncRelayCommand(ReviseSelectedAsync);
        CancelCommand = new RelayCommand(Cancel);
    }

    public string Title => "祈愿记录";
    public string Description => "分析各卡池的抽取次数、保底、UP 命中和记录范围，并维护本地抽卡档案。";
    public string ScopeText => "分析只使用本机保存的抽卡记录；修订仅修改本地副本，不改写官方返回的原始数据。";
    public string RevisionNote => "修订记录只允许调整时间或卡池编号，记录 ID、UID 和游戏身份保持不变。";

    public ObservableCollection<GachaAccountOption> Accounts { get; } = new();
    public ObservableCollection<GachaPoolOption> Pools { get; } = new();
    public IReadOnlyList<GachaRangeOption> Ranges { get; }
    public ObservableCollection<GachaPlusStatisticRow> PoolStatistics { get; } = new();
    public ObservableCollection<GachaPlusRecordRow> Records { get; } = new();

    public GachaAccountOption? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (!SetProperty(ref _selectedAccount, value)) return;
            RebuildPools();
            ApplyFilters();
        }
    }

    public GachaPoolOption? SelectedPool
    {
        get => _selectedPool;
        set
        {
            if (!SetProperty(ref _selectedPool, value)) return;
            ApplyFilters();
        }
    }

    public GachaRangeOption SelectedRange
    {
        get => _selectedRange;
        set
        {
            if (value is null || !SetProperty(ref _selectedRange, value)) return;
            ApplyFilters();
        }
    }

    public GachaPlusRecordRow? SelectedRecord
    {
        get => _selectedRecord;
        set
        {
            if (!SetProperty(ref _selectedRecord, value)) return;
            if (value is not null)
            {
                RevisionTime = value.Time;
                RevisionPool = value.Pool;
            }
            else
            {
                RevisionTime = string.Empty;
                RevisionPool = string.Empty;
            }
            OnPropertyChanged(nameof(CanRevise));
        }
    }

    public string RevisionTime
    {
        get => _revisionTime;
        set => SetProperty(ref _revisionTime, value);
    }

    public string RevisionPool
    {
        get => _revisionPool;
        set => SetProperty(ref _revisionPool, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(CanRevise));
        }
    }

    public bool IsIdle => !IsBusy;
    public bool CanRevise => SelectedRecord is not null && !IsBusy;
    public bool HasRecords => Records.Count > 0;
    public bool HasStatistics => PoolStatistics.Count > 0;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public string AnalysisSummary { get => _analysisSummary; private set => SetProperty(ref _analysisSummary, value); }
    public string CurrentPitySummary { get => _currentPitySummary; private set => SetProperty(ref _currentPitySummary, value); }
    public string UpSummary { get => _upSummary; private set => SetProperty(ref _upSummary, value); }

    public ICommand? BackCommand { get; set; }
    public ICommand RefreshCommand { get; }
    public ICommand AnalyzeCommand { get; }
    public ICommand ImportLegacyCommand { get; }
    public ICommand ExportExcelCommand { get; }
    public ICommand ReviseCommand { get; }
    public ICommand CancelCommand { get; }

    public async Task LoadAsync()
    {
        await RunAsync(async ct =>
        {
            await LoadRowsCoreAsync(ct);
            StatusText = $"已读取 {_allRows.Count} 条本地记录，可按账号、卡池和时间范围分析。";
        });
    }

    public async Task<int> ImportJsonAsync(string json, string? gameHint = null, string? uidHint = null)
    {
        int added = 0;
        await RunAsync(async ct =>
        {
            added = await ImportJsonCoreAsync(json, gameHint, uidHint, ct);
            StatusText = $"导入完成，新增 {added} 条记录。";
        });
        return added;
    }

    public void Cancel() => _operation?.Cancel();

    private void Analyze()
    {
        ApplyFilters();
        StatusText = HasStatistics ? "分析完成。" : "当前筛选条件下没有可分析记录。";
    }

    private async Task ImportLegacyAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "抽卡记录 JSON (*.json)|*.json|所有文件 (*.*)|*.*",
            Title = "导入旧格式抽卡记录",
        };
        if (dialog.ShowDialog() != true) return;

        await RunAsync(async ct =>
        {
            string json = await File.ReadAllTextAsync(dialog.FileName, ct);
            int added = await ImportJsonCoreAsync(json, GetImportGameHint(), GetImportUidHint(), ct);
            StatusText = $"旧格式导入完成，新增 {added} 条记录。";
        });
    }

    private async Task ExportExcelAsync()
    {
        var account = SelectedAccount;
        string suffix = account is null || account.IsAll ? "all" : account.Uid;
        var dialog = new SaveFileDialog
        {
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"GachaPlus-{suffix}-{DateTime.Now:yyyyMMdd}.xlsx",
            Title = "导出抽卡 Excel",
        };
        if (dialog.ShowDialog() != true) return;

        await RunAsync(async ct =>
        {
            (string? game, string? uid) = GetArchiveFilter();
            await Task.Run(() => _archive.ExportExcelTo(dialog.FileName, game, uid), ct);
            StatusText = account is null || account.IsAll ? "已导出全部账号的 Excel 抽卡明细。" : $"已导出 {account.DisplayName} 的 Excel 抽卡明细。";
        });
    }

    public async Task ReviseSelectedAsync()
    {
        if (SelectedRecord is null) return;
        var target = SelectedRecord.Row;
        string time = RevisionTime.Trim();
        string pool = RevisionPool.Trim();
        await RunAsync(async ct =>
        {
            await Task.Run(() => _archive.Revise(target.Game, target.Uid, target.Id, time, pool), ct);
            await LoadRowsCoreAsync(ct);
            SelectedRecord = Records.FirstOrDefault(x => x.Game == target.Game && x.Uid == target.Uid && x.RecordId == target.Id);
            StatusText = "本地记录修订完成。";
        });
    }

    private async Task<int> ImportJsonCoreAsync(string json, string? gameHint, string? uidHint, CancellationToken ct)
    {
        int added = await Task.Run(() => _archive.ImportAny(json, gameHint, uidHint), ct);
        await LoadRowsCoreAsync(ct);
        return added;
    }

    private async Task LoadRowsCoreAsync(CancellationToken ct)
    {
        var rows = await Task.Run(() => _archive.Read(), ct);
        ct.ThrowIfCancellationRequested();
        _allRows.Clear();
        _allRows.AddRange(_restrictToActiveGame ? rows.Where(x => x.Game == GachaGameIds.FromLauncherGame(_activeBiz().Game)) : rows);
        RebuildAccounts();
        RebuildPools();
        ApplyFilters();
    }

    private void RebuildAccounts()
    {
        string selectedKey = SelectedAccount?.Key ?? string.Empty;
        Accounts.Clear();
        Accounts.Add(new GachaAccountOption(string.Empty, string.Empty, "全部账号"));
        foreach (var group in _allRows.GroupBy(x => (x.Game, x.Uid)).OrderBy(x => x.Key.Game).ThenBy(x => x.Key.Uid))
            Accounts.Add(new GachaAccountOption(group.Key.Game, group.Key.Uid,
                $"{GachaPlusNames.GameName(group.Key.Game)} · UID {group.Key.Uid}"));

        string activeGame = GetImportGameHint() ?? string.Empty;
        _selectedAccount = Accounts.FirstOrDefault(x => x.Key == selectedKey)
            ?? Accounts.FirstOrDefault(x => !x.IsAll && x.Game == activeGame)
            ?? Accounts[0];
        OnPropertyChanged(nameof(SelectedAccount));
    }

    private void RebuildPools()
    {
        string selectedId = SelectedPool?.Id ?? string.Empty;
        Pools.Clear();
        Pools.Add(new GachaPoolOption("*", "全部卡池"));

        IEnumerable<GachaRow> source = RowsForAccount(_allRows);
        if (SelectedAccount is { IsAll: false })
        {
            foreach (var history in GachaAnalyticsService.GetDefaultPoolHistory()
                         .Where(x => x.Game == SelectedAccount!.Game)
                         .GroupBy(x => GachaAnalyticsService.CanonicalPool(x.Game, x.Pool))
                         .Select(x => x.First()))
                AddPoolIfMissing(history.Game, history.Pool, GachaAnalyticsService.CanonicalPool(history.Game, history.Pool));
            foreach (var row in source.Where(x => x.Game == SelectedAccount!.Game))
                AddPoolIfMissing(row.Game, row.Pool, GachaAnalyticsService.CanonicalPool(row.Game, row.Pool));
        }
        else
        {
            foreach (var group in source.GroupBy(x => (x.Game, Pool: GachaAnalyticsService.CanonicalPool(x.Game, x.Pool))))
                AddPoolIfMissing(group.Key.Game, group.Key.Pool, group.Key.Game + ":" + group.Key.Pool);
        }

        _selectedPool = Pools.FirstOrDefault(x => x.Id == selectedId) ?? Pools[0];
        OnPropertyChanged(nameof(SelectedPool));
    }

    private void AddPoolIfMissing(string game, string pool, string id)
    {
        if (Pools.Any(x => x.Id == id)) return;
        Pools.Add(new GachaPoolOption(id, $"{GachaPlusNames.GameName(game)} · {GachaPlusNames.PoolName(game, pool)}"));
    }

    private void ApplyFilters()
    {
        var filtered = FilterRows().ToList();
        Records.Clear();
        foreach (var row in filtered.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id.Length).ThenByDescending(x => x.Id))
            Records.Add(ToRecordRow(row));

        PoolStatistics.Clear();
        foreach (var statistics in GachaAnalyticsService.Compute(filtered))
            PoolStatistics.Add(new GachaPlusStatisticRow(statistics));

        var selectedKey = SelectedRecord is null ? string.Empty : RecordKey(SelectedRecord.Row);
        SelectedRecord = Records.FirstOrDefault(x => RecordKey(x.Row) == selectedKey) ?? Records.FirstOrDefault();
        OnPropertyChanged(nameof(HasRecords));
        OnPropertyChanged(nameof(HasStatistics));
        UpdateAnalysisText(filtered);
        RebuildDashboard(FilterRows(ignorePool: true).ToList());
    }

    private IEnumerable<GachaRow> FilterRows(bool ignorePool = false)
    {
        IEnumerable<GachaRow> rows = RowsForAccount(_allRows);
        if (!ignorePool && SelectedPool is { IsAll: false } pool)
        {
            var parts = pool.Id.Split(':', 2);
            if (parts.Length == 2)
                rows = rows.Where(x => x.Game == parts[0] && GachaAnalyticsService.CanonicalPool(x.Game, x.Pool) == parts[1]);
            else
                rows = rows.Where(x => GachaAnalyticsService.CanonicalPool(x.Game, x.Pool) == pool.Id);
        }
        if (SelectedRange.Days is int days)
        {
            DateTimeOffset cutoff = DateTimeOffset.Now.AddDays(-days);
            rows = rows.Where(x => x.Timestamp >= cutoff);
        }
        return rows;
    }

    private IEnumerable<GachaRow> RowsForAccount(IEnumerable<GachaRow> rows)
    {
        if (SelectedAccount is null or { IsAll: true }) return rows;
        return rows.Where(x => x.Game == SelectedAccount.Game && x.Uid == SelectedAccount.Uid);
    }

    private GachaPlusRecordRow ToRecordRow(GachaRow row)
    {
        string name;
        try { name = _metadata.ResolveName(row, row.Language) ?? row.Name; }
        catch { name = row.Name; }
        return new GachaPlusRecordRow(row, string.IsNullOrWhiteSpace(name) ? "未知物品" : name);
    }

    private void UpdateAnalysisText(IReadOnlyList<GachaRow> rows)
    {
        if (rows.Count == 0 || PoolStatistics.Count == 0)
        {
            AnalysisSummary = "暂无分析结果。";
            CurrentPitySummary = "当前保底：暂无可分析记录。";
            UpSummary = "UP 统计：暂无可分析记录。";
            return;
        }

        AnalysisSummary = $"共 {rows.Count} 条记录 · {PoolStatistics.Count} 个账号/卡池 · {rows.Min(x => x.Timestamp):yyyy-MM-dd} ～ {rows.Max(x => x.Timestamp):yyyy-MM-dd}";
        CurrentPitySummary = "当前保底：" + string.Join(" · ", PoolStatistics.Select(x => $"{x.PoolName} {x.SinceLastHighest} 抽"));
        int up = PoolStatistics.Sum(x => x.Statistics.UpCount);
        int nonUp = PoolStatistics.Sum(x => x.Statistics.NonUpCount);
        int unknown = PoolStatistics.Sum(x => x.Statistics.UnknownUpCount);
        UpSummary = unknown == 0
            ? $"UP 统计：{up} 次命中 · {nonUp} 次未命中"
            : $"UP 统计：{up} 次命中 · {nonUp} 次未命中 · {unknown} 次未知";
    }

    private (string? game, string? uid) GetArchiveFilter()
        => SelectedAccount is { IsAll: false } account ? (account.Game, account.Uid) : (_restrictToActiveGame ? GachaGameIds.FromLauncherGame(_activeBiz().Game) : null, null);

    private string? GetImportGameHint()
    {
        if (SelectedAccount is { IsAll: false } account) return account.Game;
        try { return GachaGameIds.FromLauncherGame(_activeBiz().Game); }
        catch { return null; }
    }

    private string? GetImportUidHint() => SelectedAccount is { IsAll: false } account ? account.Uid : null;

    private static string RecordKey(GachaRow row) => row.Game + ":" + row.Uid + ":" + row.Id;

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        ErrorText = string.Empty;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { StatusText = "操作已取消。"; }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "操作失败，请检查输入后重试。";
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }
}
