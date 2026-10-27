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

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record BeyondRoleOption(string Key, string DisplayName, string? Uid)
{
    public bool IsAll => string.IsNullOrWhiteSpace(Uid);
}

public sealed class BeyondStatisticsRow
{
    public BeyondStatisticsRow(BeyondGachaStatistics statistics)
    {
        Statistics = statistics;
    }

    public BeyondGachaStatistics Statistics { get; }
    public string Uid => Statistics.Uid;
    public string PoolName => GachaPlusNames.PoolName("hk4e_ugc", Statistics.Pool);
    public int Count => Statistics.Count;
    public int HighestRankCount => Statistics.HighestRankCount;
    public int SinceLastHighest => Statistics.SinceLastHighest;
    public string UpText => Statistics.UnknownUpCount > 0
        ? $"{Statistics.UpCount} UP / {Statistics.NonUpCount} 非 UP / {Statistics.UnknownUpCount} 未知"
        : $"{Statistics.UpCount} UP / {Statistics.NonUpCount} 非 UP";
    public string RangeText => Statistics.Start is null
        ? "—"
        : $"{Statistics.Start:yyyy-MM-dd} → {Statistics.End:yyyy-MM-dd}";
}

public sealed class BeyondRecordRow
{
    public BeyondRecordRow(GachaRow row, int pity)
    {
        Row = row;
        Pity = pity;
    }

    public GachaRow Row { get; }
    public string Uid => Row.Uid;
    public string PoolName => GachaPlusNames.PoolName("hk4e_ugc", Row.Pool);
    public string ItemName => string.IsNullOrWhiteSpace(Row.Name) ? "未命名记录" : Row.Name;
    public string ItemId => (string?)Row.Data["item_id"] ?? "—";
    public string Rank => GachaPlusNames.RankName("hk4e_ugc", Row.Rank);
    public string UpText => GachaAnalyticsService.GetIsUp(Row.Data) switch
    {
        true => "UP",
        false => "非 UP",
        _ => "未知",
    };
    public string Time => Row.Time;
    public string RecordId => Row.Id;
    public int Pity { get; }
}

public sealed class BeyondItemRow
{
    public BeyondItemRow(string itemId, string itemName, string poolName, string rank, int count, string lastTime)
    {
        ItemId = itemId;
        ItemName = itemName;
        PoolName = poolName;
        Rank = rank;
        Count = count;
        LastTime = lastTime;
    }

    public string ItemId { get; }
    public string ItemName { get; }
    public string PoolName { get; }
    public string Rank { get; }
    public int Count { get; }
    public string LastTime { get; }
}

public delegate Task<IReadOnlyList<GachaRow>> BeyondFetchDelegate(
    string link,
    string? accountUid,
    bool fullSync,
    IReadOnlyCollection<GachaRow>? existingRows,
    IProgress<string>? progress,
    CancellationToken cancellationToken);

/// <summary>
/// 千星奇域专用页面状态。它把 hk4e_ugc 与常规原神抽卡记录隔离，
/// 但仍使用同一份 UIGF v4.2 档案以便导入、备份和恢复。
/// </summary>
public sealed class BeyondViewModel : ObservableObject
{
    private readonly Func<GameBiz> _activeBiz;
    private readonly GachaArchiveService _archive;
    private readonly GenshinBeyondGachaService _service;
    private readonly BeyondFetchDelegate _fetch;
    private readonly List<GachaRow> _allRows = new();
    private CancellationTokenSource? _operation;
    private BeyondRoleOption? _selectedRole;
    private string _link = string.Empty;
    private bool _incrementalSync = true;
    private bool _isBusy;
    private string _statusText = "正在读取千星奇域本地档案。";
    private string _errorText = string.Empty;
    private string _lastSyncText = "尚未同步";
    private string _pityText = "当前保底：暂无记录";
    private double _currentPity;
    private bool _isSettingsOpen, _isInventoryOpen, _isUpdateMenuOpen;
    private double _cardWidth = 320;
    private GachaRangeOption _selectedRange = new("all", "全部记录", null);
    public IReadOnlyList<GachaRangeOption> Ranges { get; } = new[] { new GachaRangeOption("all", "全部记录", null), new GachaRangeOption("banner", "最近卡池（21 天）", 21), new GachaRangeOption("version", "最近版本（42 天）", 42) };
    public GachaRangeOption SelectedRange { get => _selectedRange; set { if (SetProperty(ref _selectedRange, value)) ApplyFilters(); } }
    public bool IsSettingsOpen { get => _isSettingsOpen; set => SetProperty(ref _isSettingsOpen, value); }
    public bool IsInventoryOpen { get => _isInventoryOpen; set => SetProperty(ref _isInventoryOpen, value); }
    public bool IsUpdateMenuOpen { get => _isUpdateMenuOpen; set => SetProperty(ref _isUpdateMenuOpen, value); }
    public double CardWidth { get => _cardWidth; set => SetProperty(ref _cardWidth, value); }
    public ObservableCollection<WishPoolCard> Cards { get; } = new();
    public ObservableCollection<WishItemSummary> ItemSummary { get; } = new();
    public bool HasCards => Cards.Count > 0;
    public ICommand CopyUrlCommand { get; }
    public ICommand UpdateRecordsCommand { get; }

    public BeyondViewModel(
        Func<GameBiz> activeBiz,
        GachaArchiveService archive,
        GenshinBeyondGachaService service,
        BeyondFetchDelegate? fetch = null)
    {
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _fetch = fetch ?? FetchWithServiceAsync;

        Roles.Add(new BeyondRoleOption("all", "全部记录", null));
        _selectedRole = Roles[0];
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        SyncCommand = new AsyncRelayCommand(SyncAsync);
        CancelCommand = new RelayCommand(Cancel);
        CopyUrlCommand = new RelayCommand(() =>
        {
            try { GenshinBeyondGachaService.ParseAuthorization(Link.Trim()); System.Windows.Clipboard.SetText(Link.Trim()); StatusText = "已复制抽卡链接 URL。"; }
            catch (Exception ex) { ErrorText = ex.Message; }
        });
        UpdateRecordsCommand = new AsyncRelayCommand(async () =>
        {
            IsUpdateMenuOpen = false;
            if (string.IsNullOrWhiteSpace(Link)) { IsSettingsOpen = true; StatusText = "请在设置中粘贴千星奇域颂愿链接后更新。"; }
            else await SyncAsync();
        });
    }

    public string Title => "千星奇域";
    public string Description => "同步千星奇域颂愿记录，查看常驻与活动卡池的保底、UP 命中和服装记录。";
    public string ScopeText => "数据使用独立的 hk4e_ugc 区段保存，与原神常规抽卡分开统计；授权链接只用于本次同步，不会写入配置文件。";
    public string AuthHint => "请从游戏内千星奇域抽卡记录页复制官方链接。链接必须来自米哈游或 HoYoverse 官方域名。";

    public ObservableCollection<BeyondRoleOption> Roles { get; } = new();
    public ObservableCollection<BeyondStatisticsRow> Statistics { get; } = new();
    public ObservableCollection<BeyondItemRow> Items { get; } = new();
    public ObservableCollection<BeyondRecordRow> Records { get; } = new();

    public BeyondRoleOption? SelectedRole
    {
        get => _selectedRole;
        set
        {
            if (!SetProperty(ref _selectedRole, value)) return;
            ApplyFilters();
        }
    }

    public string Link
    {
        get => _link;
        set => SetProperty(ref _link, value);
    }

    public bool IncrementalSync
    {
        get => _incrementalSync;
        set => SetProperty(ref _incrementalSync, value);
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
    public bool HasStatistics => Statistics.Count > 0;
    public bool HasItems => Items.Count > 0;
    public bool HasRecords => Records.Count > 0;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set => SetProperty(ref _errorText, value);
    }

    public string LastSyncText
    {
        get => _lastSyncText;
        private set => SetProperty(ref _lastSyncText, value);
    }

    public string PityText
    {
        get => _pityText;
        private set => SetProperty(ref _pityText, value);
    }

    public double CurrentPity
    {
        get => _currentPity;
        private set => SetProperty(ref _currentPity, value);
    }

    public ICommand? BackCommand { get; set; }
    public ICommand RefreshCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand CancelCommand { get; }

    public async Task LoadAsync()
    {
        await RunAsync(_ =>
        {
            LoadRowsCore();
            StatusText = _allRows.Count == 0
                ? "暂无千星奇域记录，请粘贴授权链接后同步。"
                : $"已读取 {_allRows.Count} 条千星奇域记录。";
            return Task.CompletedTask;
        });
    }

    public async Task SyncAsync()
    {
        await RunAsync(async cancellationToken =>
        {
            if (!string.Equals(_activeBiz().Game, "genshin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("千星奇域仅支持原神账号。 ");

            string link = Link.Trim();
            if (link.Length == 0) throw new InvalidDataException("请先粘贴千星奇域授权链接。");
            GenshinBeyondGachaService.ParseAuthorization(link);

            var existing = _archive.Read().Where(x => x.Game == "hk4e_ugc").ToList();
            string? uid = SelectedRole is { IsAll: false } role ? role.Uid : null;
            var progress = new Progress<string>(message => StatusText = message);
            var fetched = await _fetch(link, uid, !IncrementalSync, existing, progress, cancellationToken).ConfigureAwait(true);
            int added = _archive.Merge(fetched);
            LoadRowsCore();
            LastSyncText = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} · 新增 {added} 条";
            StatusText = fetched.Count == 0
                ? "同步完成，没有发现新的千星奇域记录。"
                : $"同步完成，读取 {fetched.Count} 条记录，新增 {added} 条。";
        });
    }

    public void Cancel() => _operation?.Cancel();

    private async Task<IReadOnlyList<GachaRow>> FetchWithServiceAsync(
        string link,
        string? accountUid,
        bool fullSync,
        IReadOnlyCollection<GachaRow>? existingRows,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
        => await _service.FetchAsync(link, accountUid, fullSync, existingRows, "zh-cn", progress, cancellationToken).ConfigureAwait(true);

    private void LoadRowsCore()
    {
        _allRows.Clear();
        _allRows.AddRange(_archive.Read()
            .Where(x => x.Game == "hk4e_ugc")
            .OrderBy(x => x.Uid, StringComparer.Ordinal)
            .ThenBy(x => long.TryParse(x.Id, out long id) ? id : long.MaxValue));
        RebuildRoles();
        ApplyFilters();
    }

    private void RebuildRoles()
    {
        string? previousUid = SelectedRole?.Uid;
        Roles.Clear();
        Roles.Add(new BeyondRoleOption("all", "全部记录", null));
        foreach (string uid in _allRows.Select(x => x.Uid).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            Roles.Add(new BeyondRoleOption(uid, $"旅行者 · {uid}", uid));
        SelectedRole = Roles.FirstOrDefault(x => x.Uid == previousUid) ?? Roles[0];
    }

    private void ApplyFilters()
    {
        string? uid = SelectedRole is { IsAll: false } role ? role.Uid : null;
        var filtered = _allRows
            .Where(x => uid is null || x.Uid == uid)
            .Where(x => SelectedRange.Days is not int days || x.Timestamp >= DateTimeOffset.Now.AddDays(-days))
            .OrderByDescending(x => x.Timestamp)
            .ToList();

        var previous = Cards.ToDictionary(x => x.Pool, x => (x.IsVisible, x.ShowHighest));
        Cards.Clear(); ItemSummary.Clear();
        foreach (var group in filtered.GroupBy(x => (x.Uid, x.Pool)).OrderBy(x => x.Key.Pool))
        {
            var card = new WishPoolCard(group.ToList(), x => x.Name, _ => null);
            if (previous.TryGetValue(card.Pool, out var state)) { card.IsVisible = state.IsVisible; card.ShowHighest = state.ShowHighest; }
            Cards.Add(card);
        }
        foreach (var group in filtered.GroupBy(x => ((string?)x.Data["item_id"] ?? x.Name, x.Rank)).OrderByDescending(x => x.Key.Rank).ThenByDescending(x => x.Count()))
            ItemSummary.Add(new WishItemSummary(group.First().Name, null, group.Key.Rank, group.Count()));
        OnPropertyChanged(nameof(HasCards));

        Statistics.Clear();
        foreach (var statistics in GenshinBeyondGachaService.ComputeStatistics(filtered))
            Statistics.Add(new BeyondStatisticsRow(statistics));

        var pityByPool = BuildPityMap(filtered);
        Records.Clear();
        foreach (var row in filtered)
            Records.Add(new BeyondRecordRow(row, pityByPool[RecordKey(row)]));

        Items.Clear();
        foreach (var group in filtered.GroupBy(x => (x.Pool, ItemId: (string?)x.Data["item_id"] ?? x.Name)))
        {
            var first = group.OrderByDescending(x => x.Timestamp).First();
            Items.Add(new BeyondItemRow(
                group.Key.ItemId,
                first.Name,
                GachaPlusNames.PoolName("hk4e_ugc", group.Key.Pool),
                GachaPlusNames.RankName("hk4e_ugc", first.Rank),
                group.Count(),
                first.Time));
        }

        CurrentPity = Statistics.Count == 0 ? 0 : Statistics.Max(x => x.SinceLastHighest);
        PityText = Statistics.Count == 0
            ? "当前保底：暂无记录"
            : "当前保底：" + string.Join(" · ", Statistics.Select(x => $"{x.PoolName} {x.SinceLastHighest} 抽"));
        OnPropertyChanged(nameof(HasStatistics));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasRecords));
    }

    private static Dictionary<string, int> BuildPityMap(IEnumerable<GachaRow> rows)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(x => (x.Uid, x.Pool)))
        {
            int pity = 0;
            bool isStandard = group.Key.Pool == "1000";
            foreach (var row in group.OrderBy(x => long.TryParse(x.Id, out long id) ? id : long.MaxValue))
            {
                pity++;
                result[RecordKey(row)] = pity;
                if ((isStandard && row.Rank == "4") || (!isStandard && row.Rank == "5")) pity = 0;
            }
        }
        return result;
    }

    private static string RecordKey(GachaRow row) => row.Uid + ":" + row.Pool + ":" + row.Id;

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            await operation(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText = "操作已取消。";
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
            StatusText = "操作失败，请检查授权链接后重试。";
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }
}
