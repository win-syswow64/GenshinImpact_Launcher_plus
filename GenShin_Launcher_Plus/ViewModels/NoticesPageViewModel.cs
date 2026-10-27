using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record NoticeGameOption(string Id, string DisplayName);

public sealed record NoticeCategoryOption(string Value, string DisplayName);

public sealed class NoticeListItem : ObservableObject
{
    private bool _isRead;

    public NoticeListItem(GameNewsItem item, string gameBiz, GameNoticeReadStateService readState)
    {
        Item = item;
        GameBiz = gameBiz;
        _isRead = readState.IsRead(gameBiz, item);
    }

    public GameNewsItem Item { get; }
    public string GameBiz { get; }
    public string Title => Item.Title;
    public string Link => Item.Link;
    public string Date => Item.Date;
    public string Category => Item.Category;
    public bool IsRead
    {
        get => _isRead;
        private set
        {
            if (!SetProperty(ref _isRead, value)) return;
            OnPropertyChanged(nameof(ReadText));
        }
    }

    public string ReadText => IsRead ? "已读" : "未读";

    public void MarkRead() => IsRead = true;
}

/// <summary>
/// Real game-notice page backed by the official HoYoPlay launcher content API.
/// Filtering and read markers are local; opening an article remains inside the
/// existing official notice browser and never accepts non-http links.
/// </summary>
public sealed class NoticesPageViewModel : ObservableObject
{
    private readonly Func<GameBiz> _activeBiz;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<GameNewsItem>>> _fetch;
    private readonly GameNoticeReadStateService _readState;
    private readonly Func<string, bool> _getShowNews;
    private readonly Action<string, bool> _setShowNews;
    private readonly Action<string> _openArticle;
    private readonly List<NoticeListItem> _allItems = new();
    private CancellationTokenSource? _refreshCts;
    private NoticeGameOption? _selectedGame;
    private NoticeCategoryOption _selectedCategory;
    private bool _unreadOnly;
    private bool _isBusy;
    private string _statusText = "选择游戏后点击刷新，获取官方公告。";
    private string _errorText = string.Empty;
    private ICommand? _backCommand;

    public NoticesPageViewModel(
        Func<GameBiz> activeBiz,
        Func<string, CancellationToken, Task<IReadOnlyList<GameNewsItem>>>? fetch = null,
        GameNoticeReadStateService? readState = null,
        Func<string, bool>? getShowNews = null,
        Action<string, bool>? setShowNews = null,
        Action<string>? openArticle = null)
    {
        _activeBiz = activeBiz ?? throw new ArgumentNullException(nameof(activeBiz));
        _fetch = fetch ?? ((biz, ct) => HoYoPlayApiService.GetGameNewsAsync(biz, ct));
        _readState = readState ?? new GameNoticeReadStateService();
        _getShowNews = getShowNews ?? (_ => true);
        _setShowNews = setShowNews ?? ((_, _) => { });
        _openArticle = openArticle ?? (_ => { });

        Games = GameProfiles.All.Select(x => new NoticeGameOption(x.Id, x.DisplayName)).ToList();
        Categories = new[]
        {
            new NoticeCategoryOption(string.Empty, "全部"),
            new NoticeCategoryOption("活动", "活动"),
            new NoticeCategoryOption("公告", "公告"),
            new NoticeCategoryOption("资讯", "资讯"),
        };

        var active = _activeBiz();
        _selectedGame = Games.FirstOrDefault(x => string.Equals(x.Id, active.Game, StringComparison.OrdinalIgnoreCase))
            ?? Games.FirstOrDefault();
        _selectedCategory = Categories[0];

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        OpenNoticeCommand = new RelayCommand<NoticeListItem>(OpenNotice);
        MarkAllReadCommand = new RelayCommand(MarkAllRead, () => HasUnread);
        RefreshAccountsForGame();
    }

    public string Title => "游戏内公告";
    public string Description => "获取官方 HoYoPlay 公告、活动和资讯，支持按游戏与分类筛选；公告链接会在官方页面中打开。";
    public string ScopeText => "公告来源为官方启动器内容接口；已读标记只保存在本机，不会修改官方账号或游戏数据。";

    public IReadOnlyList<NoticeGameOption> Games { get; }
    public IReadOnlyList<NoticeCategoryOption> Categories { get; }
    public ObservableCollection<NoticeListItem> Items { get; } = new();

    public NoticeGameOption? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!SetProperty(ref _selectedGame, value)) return;
            OnPropertyChanged(nameof(CurrentGameBiz));
            OnPropertyChanged(nameof(ShowGameNews));
            OnPropertyChanged(nameof(HasUnread));
            UpdateMarkAllCommand();
        }
    }

    public NoticeCategoryOption SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (value is null || !SetProperty(ref _selectedCategory, value)) return;
            ApplyFilters();
        }
    }

    public bool UnreadOnly
    {
        get => _unreadOnly;
        set
        {
            if (!SetProperty(ref _unreadOnly, value)) return;
            ApplyFilters();
        }
    }

    public string CurrentGameBiz => ResolveGameBiz().Value;
    public bool ShowGameNews
    {
        get => _getShowNews(CurrentGameBiz);
        set
        {
            if (value == ShowGameNews) return;
            _setShowNews(CurrentGameBiz, value);
            OnPropertyChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            if (RefreshCommand is AsyncRelayCommand refresh) refresh.NotifyCanExecuteChanged();
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public bool HasItems => Items.Count > 0;
    public bool HasUnread => _allItems.Any(x => !x.IsRead);
    public string UnreadText => $"未读 {(_allItems.Count(x => !x.IsRead))} 条";

    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }
    public ICommand RefreshCommand { get; }
    public ICommand OpenNoticeCommand { get; }
    public ICommand MarkAllReadCommand { get; }

    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        _refreshCts?.Cancel();
        var refresh = new CancellationTokenSource();
        _refreshCts = refresh;
        string gameBiz = ResolveGameBiz().Value;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "正在获取官方公告…";
        try
        {
            var news = await _fetch(gameBiz, refresh.Token).ConfigureAwait(true);
            refresh.Token.ThrowIfCancellationRequested();
            _allItems.Clear();
            _allItems.AddRange(news
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Title) && !string.IsNullOrWhiteSpace(x.Link))
                .Select(x => new NoticeListItem(x, gameBiz, _readState)));
            ApplyFilters();
            StatusText = _allItems.Count == 0
                ? "官方暂未返回公告，点击刷新重试。"
                : $"已更新 {_allItems.Count} 条官方内容，{UnreadText}。";
        }
        catch (OperationCanceledException) when (refresh.Token.IsCancellationRequested)
        {
            StatusText = "公告刷新已取消。";
        }
        catch (Exception)
        {
            ErrorText = "公告加载失败，请检查网络后重试。";
            StatusText = "未能获取官方公告。";
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, refresh))
            {
                _refreshCts = null;
                IsBusy = false;
            }
            refresh.Dispose();
        }
    }

    public void Cancel() => _refreshCts?.Cancel();

    private void OpenNotice(NoticeListItem? item)
    {
        if (item is null) return;
        _readState.MarkRead(item.GameBiz, item.Item);
        item.MarkRead();
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadText));
        UpdateMarkAllCommand();
        ApplyFilters();
        _openArticle(item.Link);
    }

    private void MarkAllRead()
    {
        string gameBiz = ResolveGameBiz().Value;
        _readState.MarkAllRead(gameBiz, _allItems.Select(x => x.Item));
        foreach (var item in _allItems) item.MarkRead();
        ApplyFilters();
        StatusText = "当前游戏公告已全部标记为已读。";
    }

    private void ApplyFilters()
    {
        Items.Clear();
        foreach (var item in _allItems.Where(MatchesFilter)) Items.Add(item);
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadText));
        UpdateMarkAllCommand();
    }

    private bool MatchesFilter(NoticeListItem item)
        => (string.IsNullOrWhiteSpace(SelectedCategory.Value) || item.Category == SelectedCategory.Value) &&
            (!UnreadOnly || !item.IsRead);

    private GameBiz ResolveGameBiz()
    {
        var active = _activeBiz();
        string game = SelectedGame?.Id ?? active.Game;
        string server = string.Equals(game, active.Game, StringComparison.OrdinalIgnoreCase)
            ? active.Server
            : active.IsGlobalServer() ? "global" : "cn";
        if (string.IsNullOrWhiteSpace(server)) server = "cn";
        return new GameBiz($"{game}_{server}");
    }

    private void UpdateMarkAllCommand()
    {
        if (MarkAllReadCommand is RelayCommand command) command.NotifyCanExecuteChanged();
    }

    private void RefreshAccountsForGame()
    {
        OnPropertyChanged(nameof(CurrentGameBiz));
        OnPropertyChanged(nameof(ShowGameNews));
    }
}
