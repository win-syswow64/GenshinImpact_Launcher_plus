using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed partial class GachaPlusViewModel
{
    private Func<string> _installPath = () => "";
    private bool _restrictToActiveGame;
    private string _link = "";
    private double _cardWidth = 320;
    public double CardWidth { get => _cardWidth; set => SetProperty(ref _cardWidth, value); }
    private readonly Dictionary<string, string> _sessionLinks = new();
    private bool _isSettingsOpen, _isInventoryOpen, _isRecordsOpen, _isUpdateMenuOpen;
    public ObservableCollection<WishPoolCard> Cards { get; } = new();
    public ObservableCollection<WishItemSummary> ItemSummary { get; } = new();
    public bool HasCards => Cards.Count > 0;
    public bool IsSettingsOpen { get => _isSettingsOpen; set => SetProperty(ref _isSettingsOpen, value); }
    public bool IsInventoryOpen { get => _isInventoryOpen; set => SetProperty(ref _isInventoryOpen, value); }
    public bool IsRecordsOpen { get => _isRecordsOpen; set => SetProperty(ref _isRecordsOpen, value); }
    public bool IsUpdateMenuOpen { get => _isUpdateMenuOpen; set => SetProperty(ref _isUpdateMenuOpen, value); }
    public string Link { get => _link; set => SetProperty(ref _link, value); }
    public ICommand RefreshIconsCommand { get; private set; } = null!;
    public ICommand UpdateRecordsCommand { get; private set; } = null!;
    public ICommand SyncLinkCommand { get; private set; } = null!;
    public ICommand CopyUrlCommand { get; private set; } = null!;
    public ICommand ExportArchiveCommand { get; private set; } = null!;
    public ICommand DeleteAccountCommand { get; private set; } = null!;

    private void InitializeDashboard(Func<string>? installPath, bool restrictToActiveGame)
    {
        _installPath = installPath ?? (() => "");
        _restrictToActiveGame = restrictToActiveGame;
        RefreshIconsCommand = new AsyncRelayCommand(() => RefreshIconsAsync(force: true));
        UpdateRecordsCommand = new AsyncRelayCommand(() => SyncRecordsAsync(fromCache: true));
        SyncLinkCommand = new AsyncRelayCommand(() => SyncRecordsAsync(fromCache: false));
        CopyUrlCommand = new AsyncRelayCommand(CopyUrlAsync);
        ExportArchiveCommand = new AsyncRelayCommand(ExportArchiveAsync);
        DeleteAccountCommand = new AsyncRelayCommand(DeleteAccountAsync);
    }

    private void RebuildDashboard(IReadOnlyList<GachaRow> rows)
    {
        var previous = Cards.ToDictionary(x => x.Pool, x => (x.IsVisible, x.ShowHighest));
        IReadOnlyList<GachaItemMetadata> metadata;
        try { metadata = _metadata.Read(); } catch { metadata = Array.Empty<GachaItemMetadata>(); }
        var index = metadata.GroupBy(x => (x.Game, x.ItemId)).ToDictionary(x => x.Key, x => x.ToList());
        var names = metadata.GroupBy(x => (x.Game, x.Name)).ToDictionary(x => x.Key, x => x.ToList());
        GachaItemMetadata? Item(GachaRow row)
        {
            if (!index.TryGetValue((row.Game, (string?)row.Data["item_id"] ?? ""), out var items) &&
                !names.TryGetValue((row.Game, row.Name), out items)) return null;
            return items.FirstOrDefault(x => string.Equals(x.Language, row.Language, StringComparison.OrdinalIgnoreCase)) ?? items.FirstOrDefault();
        }
        string Name(GachaRow row) => Item(row)?.Name ?? (string.IsNullOrWhiteSpace(row.Name) ? "未知物品" : row.Name);
        string? Icon(GachaRow row)
        {
            string? path = Item(row)?.Icon;
            return Uri.TryCreate(path, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.IsFile && File.Exists(uri.LocalPath)) ? path : null;
        }
        Cards.Clear(); ItemSummary.Clear();
        foreach (var group in rows.GroupBy(x => (x.Game, x.Uid, Pool: GachaAnalyticsService.CanonicalPool(x.Game, x.Pool))).OrderBy(x => PoolOrder(x.Key.Game, x.Key.Pool)))
        {
            var card = new WishPoolCard(group.ToList(), Name, Icon);
            if (previous.TryGetValue(card.Pool, out var state)) { card.IsVisible = state.IsVisible; card.ShowHighest = state.ShowHighest; }
            Cards.Add(card);
        }
        string Identity(GachaRow row)
        {
            string? id = (string?)row.Data["item_id"];
            return !string.IsNullOrWhiteSpace(id) && id != "0" ? id : "name:" + row.Name;
        }
        foreach (var group in rows.GroupBy(x => (x.Game, Id: Identity(x), x.Rank))
                     .OrderByDescending(x => x.Key.Rank).ThenByDescending(x => x.Count()).ThenBy(x => Name(x.First())))
            ItemSummary.Add(new(Name(group.First()), Icon(group.First()), group.Key.Rank, group.Count()));
        OnPropertyChanged(nameof(HasCards));
    }

    private static int PoolOrder(string game, string pool) => (game, pool) switch
    {
        ("hk4e", "200") or ("hkrpg", "1") or ("nap", "1") => 0,
        ("hk4e", "301") or ("hkrpg", "11") or ("nap", "2") or ("nap", "102") => 1,
        ("hk4e", "302") or ("hkrpg", "12") or ("nap", "3") or ("nap", "103") => 2,
        _ => 3
    };

    // Links contain short-lived authorization and are retained only in memory, never in archives or logs.
    public async Task<string> GetCopyUrlAsync(System.Threading.CancellationToken ct = default)
    {
        var biz = _activeBiz();
        string key = biz.Value;
        string url = Link.Trim();
        if (url.Length == 0 && !_sessionLinks.TryGetValue(key, out url!))
            url = await GachaCacheReader.FindAsync(biz, _installPath(), ct);
        GachaSyncService.ParseAuthorization(url, biz);
        _sessionLinks[key] = url;
        return url;
    }

    public async Task RefreshIconsAsync(bool force = false)
    {
        var biz = _activeBiz();
        if (!HasCards || IsBusy || Models.GameProfiles.FindById(biz.Game)?.Gacha == null) return;
        string game = GachaGameIds.FromLauncherGame(biz.Game);
        try { if (!force && _metadata.HasPortraitMetadata && _metadata.Read().Any(x => x.Game == game && !string.IsNullOrEmpty(x.Icon))) return; }
        catch { }
        await RunAsync(async ct =>
        {
            try
            {
                var items = await WishItemMetadataClient.FetchAsync(biz, ct);
                _metadata.Replace(game, "zh-cn", items);
                ApplyFilters();
                StatusText = "物品图标已更新。";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { StatusText = "图标请求超时，继续显示本地记录和已缓存头像。"; }
            catch (OperationCanceledException) { throw; }
            catch { StatusText = "物品图标暂时不可用，继续显示本地记录。"; }
        });
    }

    private Task CopyUrlAsync() => RunAsync(async ct =>
    {
        string url = await GetCopyUrlAsync(ct);
        bool copied = false;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetText(url); copied = true; break; }
            catch (System.Runtime.InteropServices.COMException) { await Task.Delay(80, ct); }
        }
        if (!copied) throw new InvalidOperationException("剪贴板暂时不可用，请稍后重试。");
        StatusText = "已复制抽卡链接 URL。";
    });

    private Task SyncRecordsAsync(bool fromCache) => RunAsync(async ct =>
    {
        IsUpdateMenuOpen = false;
        var biz = _activeBiz();
        string url = fromCache ? await GachaCacheReader.FindAsync(biz, _installPath(), ct) : await GetCopyUrlAsync(ct);
        GachaSyncService.ParseAuthorization(url, biz);
        _sessionLinks[biz.Value] = url;
        var existing = _allRows.ToList();
        var result = await new GachaSyncService().SyncAsync(_archive, biz, url,
            new GachaSyncOptions(FullSync: false, ExistingRows: existing), new Progress<string>(x => StatusText = x), ct);
        ct.ThrowIfCancellationRequested();
        await LoadRowsCoreAsync(ct);
        SelectedAccount = Accounts.FirstOrDefault(x => x.Game == GachaGameIds.FromLauncherGame(biz.Game) && x.Uid == result.AccountUid) ?? SelectedAccount;
        StatusText = $"更新完成，新增 {result.Added} 条记录。";
        Link = "";
    });

    private async Task ExportArchiveAsync()
    {
        var dialog = new SaveFileDialog { Filter = "UIGF JSON (*.json)|*.json", FileName = "WishRecords.json" };
        if (dialog.ShowDialog() != true) return;
        await RunAsync(async ct =>
        {
            var (game, uid) = GetArchiveFilter();
            game ??= _restrictToActiveGame ? GachaGameIds.FromLauncherGame(_activeBiz().Game) : null;
            var rows = await Task.Run(() => _archive.Read(game, uid), ct);
            await File.WriteAllTextAsync(dialog.FileName, GachaArchiveService.Export(rows).ToString(), ct);
            StatusText = "已导出 UIGF 档案。";
        });
    }

    private async Task DeleteAccountAsync()
    {
        if (SelectedAccount is not { IsAll: false } account) { StatusText = "请先选择要删除记录的 UID。"; return; }
        var preview = _archive.PreviewDelete(new GachaDeleteFilter(account.Game, account.Uid));
        if (MessageBox.Show($"删除 {GachaPlusNames.GameName(account.Game)} UID {account.Uid} 的 {preview.Count} 条本地记录？建议先导出备份。", "删除记录", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await RunAsync(async ct => { int count = await Task.Run(() => _archive.DeleteAccount(account.Game, account.Uid), ct); await LoadRowsCoreAsync(ct); StatusText = $"已删除 {count} 条本地记录。"; });
    }
}
