using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record CommunityDisplayItem(string PageTitle, string Key, string Title, string Value, string Period);
public sealed record CommunityNavigationItem(CommunityPageKind Kind, string Name, string Icon);

public sealed class CommunityRecordsViewModel : ObservableObject
{
    private readonly CommunityAuthService _auth;
    private readonly CommunityRecordService _records;
    private readonly CommunitySelfQueryService? _selfQuery;
    private readonly string _launcherGame;
    private readonly string _route;
    private CommunityRegion _selectedRegion = CommunityRegion.China;
    private CommunityAccount? _selectedAccount;
    private CommunityRole? _selectedRole;
    private CommunityLoginSession? _loginSession;
    private string _loginUrl = string.Empty;
    private string _status = "请选择社区账号后刷新；首次使用可网页登录或导入凭据。";
    private string _error = string.Empty;
    private bool _busy;
    private IReadOnlyList<CommunityAccount> _accounts = Array.Empty<CommunityAccount>();
    private IReadOnlyList<CommunityRole> _roles = Array.Empty<CommunityRole>();
    private IReadOnlyList<CommunityDisplayItem> _items = Array.Empty<CommunityDisplayItem>();
    private string _selfQueryUrl = string.Empty;
    private string _selfQueryStatus = string.Empty;
    private CommunityQueryType _selectedQueryType;
    private IReadOnlyList<CommunityQueryItem> _selfQueryItems = Array.Empty<CommunityQueryItem>();
    private CommunityQueryUserInfo? _selfQueryUser;
    private CommunityNavigationItem? _selectedPage;
    private CancellationTokenSource? _refreshCancellation;
    private bool _updatingSelectors;

    public CommunityRecordsViewModel(string route, string launcherGame, CommunityAuthService auth, CommunityRecordService records,
        CommunitySelfQueryService? selfQuery = null, CommunityPageKind? previousPage = null,
        CommunityRegion region = CommunityRegion.China, string? previousAccountId = null)
    {
        _route = route;
        _launcherGame = launcherGame;
        _auth = auth;
        _records = records;
        _selfQuery = selfQuery;
        _selectedQueryType = QueryTypes.FirstOrDefault();
        _selectedRegion = region;
        RefreshAccounts(previousAccountId);
        BeginLoginCommand = new RelayCommand(BeginLogin);
        ImportCredentialsCommand = new AsyncRelayCommand(ImportCredentialsAsync);
        CancelLoginCommand = new RelayCommand(CancelLogin);
        RemoveAccountCommand = new RelayCommand<CommunityAccount>(RemoveAccount);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        InitializeSelfQueryCommand = new RelayCommand(InitializeSelfQuery);
        FetchSelfQueryCommand = new AsyncRelayCommand(FetchSelfQueryAsync, () => !IsBusy);
        Pages = BuildNavigation(launcherGame);
        _selectedPage = Pages.FirstOrDefault(item => item.Kind == previousPage);
        if (_selectedPage == null && (route == "records-monthly" || previousPage is { } month && IsMonthlyPage(month)))
            _selectedPage = Pages.FirstOrDefault(item => IsMonthlyPage(item.Kind));
        if (_selectedPage == null && route == "daily")
            _selectedPage = Pages.FirstOrDefault(item => item.Kind == CommunityPageKind.DailyNote);
        if (_selectedPage == null && (previousPage.HasValue || route == "records-" + launcherGame))
            _selectedPage = Pages.FirstOrDefault(item => !IsMonthlyPage(item.Kind) && item.Kind != CommunityPageKind.DailyNote);
        _selectedPage ??= Pages.FirstOrDefault();
        if (Pages.Count == 0) Status = "当前游戏暂无可用的战绩与便笺。";
    }

    public IReadOnlyList<CommunityNavigationItem> Pages { get; }
    public CommunityNavigationItem? SelectedPage
    {
        get => _selectedPage;
        set { if (SetProperty(ref _selectedPage, value)) { ClearDisplayedData(); OnPropertyChanged(nameof(PageTitle)); } }
    }
    public string PageTitle => SelectedPage?.Name ?? "战绩与便笺";
    public void Cancel() => _refreshCancellation?.Cancel();
    private void ClearDisplayedData()
    {
        Cancel(); Items = Array.Empty<CommunityDisplayItem>(); ErrorText = string.Empty;
        OnPropertyChanged(nameof(HasItems));
    }
    private static IReadOnlyList<CommunityNavigationItem> BuildNavigation(string game)
    {
        var kinds = PageKindsForRoute("records-" + game, game).ToList();
        if (kinds.Count == 0) return Array.Empty<CommunityNavigationItem>();
        foreach (var kind in PageKindsForRoute("records-monthly", game)) if (!kinds.Contains(kind)) kinds.Insert(0, kind);
        kinds.Add(CommunityPageKind.DailyNote);
        return kinds.Select(x => new CommunityNavigationItem(x, x.Title().Split(" · ").Last(), "\uE734")).ToList();
    }

    private static bool IsMonthlyPage(CommunityPageKind kind) => kind is CommunityPageKind.GenshinTravelersDiary
        or CommunityPageKind.StarRailTrailblazeCalendar or CommunityPageKind.ZzzInterKnotMonthlyReport;

    public string Route => _route;
    public string Game => _launcherGame;
    public string ContextLabel => $"{_launcherGame} · 社区数据";
    public string Title => _route switch
    {
        "community" => "米游社 / HoYoLAB 账号",
        "daily" => "实时便笺",
        "records-genshin" => "原神战绩",
        "records-starrail" => "星铁战绩",
        "records-zzz" => "绝区零战绩",
        "records-monthly" => "月度报告",
        "self-query" => "资源自助查询",
        _ => "社区战绩",
    };
    public string Description => "数据按区域、社区账号、游戏角色和期次隔离；权限不足、过期和缓存回退会明确显示。";
    public bool IsSelfQuery => _route == "self-query";
    public IReadOnlyList<CommunityRegion> Regions { get; } = Enum.GetValues<CommunityRegion>();
    public IReadOnlyList<CommunityAccount> Accounts { get => _accounts; private set => SetProperty(ref _accounts, value); }
    public IReadOnlyList<CommunityRole> Roles { get => _roles; private set => SetProperty(ref _roles, value); }
    public IReadOnlyList<CommunityDisplayItem> Items { get => _items; private set => SetProperty(ref _items, value); }
    public CommunityRegion SelectedRegion { get => _selectedRegion; set => SetProperty(ref _selectedRegion, value); }
    public CommunityAccount? SelectedAccount { get => _selectedAccount; set { if (SetProperty(ref _selectedAccount, value) && !_updatingSelectors) { ClearDisplayedData(); Roles = Array.Empty<CommunityRole>(); _selectedRole = null; OnPropertyChanged(nameof(SelectedRole)); OnPropertyChanged(nameof(HasRoles)); } } }
    public CommunityRole? SelectedRole { get => _selectedRole; set { if (SetProperty(ref _selectedRole, value) && !_updatingSelectors) ClearDisplayedData(); } }
    public CommunityLoginSession? LoginSession { get => _loginSession; private set => SetProperty(ref _loginSession, value); }
    public string LoginUrl { get => _loginUrl; private set => SetProperty(ref _loginUrl, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ErrorText { get => _error; private set => SetProperty(ref _error, value); }
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            if (RefreshCommand is AsyncRelayCommand refresh) refresh.NotifyCanExecuteChanged();
            if (FetchSelfQueryCommand is AsyncRelayCommand query) query.NotifyCanExecuteChanged();
        }
    }
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasRoles => Roles.Count > 0;
    public bool HasItems => Items.Count > 0;
    public bool HasLoginSession => LoginSession != null;
    public string SelfQueryUrl { get => _selfQueryUrl; set => SetProperty(ref _selfQueryUrl, value); }
    public string SelfQueryStatus { get => _selfQueryStatus; private set => SetProperty(ref _selfQueryStatus, value); }
    public IReadOnlyList<CommunityQueryType> QueryTypes => _launcherGame.ToLowerInvariant() switch
    {
        "genshin" => new[] { CommunityQueryType.GenshinPrimogem, CommunityQueryType.GenshinCrystal, CommunityQueryType.GenshinResin, CommunityQueryType.GenshinArtifact, CommunityQueryType.GenshinWeapon, CommunityQueryType.GenshinBeyondCrystal, CommunityQueryType.GenshinBeyondGachaCoin },
        "starrail" => new[] { CommunityQueryType.StarRailStellar, CommunityQueryType.StarRailDreams, CommunityQueryType.StarRailRelic, CommunityQueryType.StarRailLightCone, CommunityQueryType.StarRailPower },
        "zzz" => new[] { CommunityQueryType.ZzzMonochrome, CommunityQueryType.ZzzPolychrome, CommunityQueryType.ZzzPurchaseGift, CommunityQueryType.ZzzBattery, CommunityQueryType.ZzzEngine, CommunityQueryType.ZzzDisk, CommunityQueryType.ZzzBattlePass },
        _ => Array.Empty<CommunityQueryType>(),
    };
    public CommunityQueryType SelectedQueryType { get => _selectedQueryType; set => SetProperty(ref _selectedQueryType, value); }
    public IReadOnlyList<CommunityQueryItem> SelfQueryItems { get => _selfQueryItems; private set { if (SetProperty(ref _selfQueryItems, value)) OnPropertyChanged(nameof(HasSelfQueryItems)); } }
    public CommunityQueryUserInfo? SelfQueryUser { get => _selfQueryUser; private set => SetProperty(ref _selfQueryUser, value); }
    public bool HasSelfQueryItems => SelfQueryItems.Count > 0;

    public ICommand BeginLoginCommand { get; }
    public ICommand ImportCredentialsCommand { get; }
    public ICommand CancelLoginCommand { get; }
    public ICommand RemoveAccountCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand InitializeSelfQueryCommand { get; }
    public ICommand FetchSelfQueryCommand { get; }

    public void RefreshAccounts(string? preferredAccountId = null)
    {
        string? previous = preferredAccountId ?? SelectedAccount?.Id;
        _updatingSelectors = true;
        try
        {
            Accounts = _auth.GetAccounts();
            _selectedAccount = Accounts.FirstOrDefault(x => x.Id == previous)
                ?? Accounts.FirstOrDefault(x => x.Region == SelectedRegion) ?? Accounts.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedAccount));
        }
        finally { _updatingSelectors = false; }
        OnPropertyChanged(nameof(HasAccounts));
    }

    private void BeginLogin()
    {
        LoginSession = _auth.BeginLogin(SelectedRegion);
        LoginUrl = LoginSession.LoginUri.AbsoluteUri;
        Status = $"已创建{(SelectedRegion == CommunityRegion.China ? "米游社" : "HoYoLAB")}登录会话；完成官方登录后由 WebBridge 回填，不要复制凭据到日志。";
        ErrorText = string.Empty;
        var window = new Views.CommunityLoginWindow(_auth, LoginSession)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        if (window.ShowDialog() == true && window.Account != null)
        {
            RefreshAccounts();
            SelectedAccount = Accounts.FirstOrDefault(x => x.Id == window.Account.Id);
            SelectedRole = null;
            Roles = Array.Empty<CommunityRole>();
            Items = Array.Empty<CommunityDisplayItem>();
            Status = "账号登录成功，可以刷新角色和数据。";
        }
        else Status = "登录已取消或未完成。";
        LoginSession = null;
        LoginUrl = string.Empty;
        OnPropertyChanged(nameof(HasLoginSession));
        if (SelectedAccount != null && window.Account != null) RefreshCommand.Execute(null);
    }

    private void CancelLogin()
    {
        if (LoginSession != null) _auth.CancelLogin(LoginSession.Id);
        LoginSession = null;
        LoginUrl = string.Empty;
        Status = "登录会话已取消。";
        OnPropertyChanged(nameof(HasLoginSession));
    }

    private async Task ImportCredentialsAsync()
    {
        var window = new Views.CommunityCredentialImportWindow(_auth, SelectedRegion)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        if (window.ShowDialog() != true || window.Account == null) return;
        Cancel();
        // Finish an earlier cancelled refresh before selecting the imported account.
        if (RefreshCommand is IAsyncRelayCommand refresh && refresh.ExecutionTask is { } pending)
            await pending.ConfigureAwait(true);
        ClearDisplayedData();
        RefreshAccounts();
        SelectedAccount = Accounts.FirstOrDefault(x => x.Id == window.Account.Id);
        Status = "账号导入成功，正在刷新角色和数据。";
        if (RefreshCommand is IAsyncRelayCommand command) await command.ExecuteAsync(null).ConfigureAwait(true);
    }

    private void RemoveAccount(CommunityAccount? account)
    {
        if (account == null || !_auth.RemoveAccount(account.Id)) return;
        if (SelectedAccount?.Id == account.Id)
        {
            SelectedAccount = null;
            SelectedRole = null;
            Roles = Array.Empty<CommunityRole>();
            Items = Array.Empty<CommunityDisplayItem>();
        }
        RefreshAccounts();
        Status = "已移除社区账号及其凭据。";
        OnPropertyChanged(nameof(HasRoles));
        OnPropertyChanged(nameof(HasItems));
    }

    private void InitializeSelfQuery()
    {
        ErrorText = string.Empty;
        SelfQueryItems = Array.Empty<CommunityQueryItem>();
        SelfQueryUser = null;
        if (_selfQuery is null)
        {
            ErrorText = "Community self-query service is not registered.";
            return;
        }
        try
        {
            string server = SelectedRegion == CommunityRegion.China ? "cn" : "global";
            var session = _selfQuery.Initialize(SelfQueryUrl, new GameBizParts($"{_launcherGame}_{server}"));
            SelfQueryStatus = $"Official {session.Region} self-query link accepted; expires {session.ExpiresAt.LocalDateTime:g}.";
            Status = "Self-query authorization initialized. Choose a query and fetch it.";
        }
        catch (Exception ex)
        {
            SelfQueryStatus = string.Empty;
            ErrorText = "The self-query link is invalid: " + ex.Message;
        }
    }

    private async Task FetchSelfQueryAsync()
    {
        if (IsBusy || _selfQuery?.CurrentSession is null)
        {
            if (_selfQuery?.CurrentSession is null) ErrorText = "Initialize an official self-query link first.";
            return;
        }
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var user = await _selfQuery.GetUserInfoAsync().ConfigureAwait(true);
            SelfQueryUser = user;
            var result = await _selfQuery.FetchAllAsync(SelectedQueryType, size: 50).ConfigureAwait(true);
            SelfQueryItems = result.Items;
            SelfQueryStatus = $"UID {user.Uid} · {result.Items.Count} records; added {result.AddedTotal}, consumed {result.ConsumedTotal}.";
            Status = "Self-query completed; credentials remain in the current session only.";
        }
        catch (OperationCanceledException) { SelfQueryStatus = "Self-query was cancelled."; }
        catch (CommunityCredentialExpiredException) { ErrorText = "The self-query authorization has expired; create a new official link."; }
        catch (CommunityRateLimitException) { ErrorText = "The self-query service is rate limiting requests; try again later."; }
        catch (Exception ex) { ErrorText = "Self-query failed: " + ex.Message; }
        finally { IsBusy = false; }
    }

    private async Task RefreshAsync()
    {
        if (IsBusy || Pages.Count == 0) return;
        IsBusy = true;
        ErrorText = string.Empty;
        using var cancellation = new CancellationTokenSource();
        _refreshCancellation = cancellation;
        try
        {
            RefreshAccounts();
            if (SelectedAccount == null)
            {
                Status = "尚未添加社区账号，请先网页登录或导入 stoken / Cookie。";
                return;
            }
            string? previousRole = SelectedRole?.Key;
            var roles = (await _auth.GetRolesAsync(SelectedAccount, _launcherGame, cancellation.Token).ConfigureAwait(true)).ToList();
            cancellation.Token.ThrowIfCancellationRequested();
            _updatingSelectors = true;
            try
            {
                Roles = roles;
                _selectedRole = roles.FirstOrDefault(x => x.Key == previousRole) ?? roles.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedRole));
            }
            finally { _updatingSelectors = false; }
            OnPropertyChanged(nameof(HasRoles));
            if (SelectedRole == null)
            {
                Status = "当前社区账号没有该游戏角色，或角色权限尚未开放。";
                Items = Array.Empty<CommunityDisplayItem>();
                OnPropertyChanged(nameof(HasItems));
                return;
            }
            var pages = await LoadPagesAsync(SelectedRole, cancellation.Token).ConfigureAwait(true);
            cancellation.Token.ThrowIfCancellationRequested();
            Items = pages.SelectMany(x => x.Items.Select(item => new CommunityDisplayItem(
                x.Kind.Title(), item.Key, item.Title, item.Value, item.Period))).ToList();
            Status = pages.All(x => x.FromCache)
                ? $"已使用角色 {SelectedRole.Nickname} 的离线缓存，共 {Items.Count} 条。"
                : $"已更新角色 {SelectedRole.Nickname}，共 {Items.Count} 条记录。";
            OnPropertyChanged(nameof(HasItems));
        }
        catch (OperationCanceledException) { Status = "刷新已取消。"; }
        catch (CommunityCredentialExpiredException) { ErrorText = "社区登录已过期，请重新登录；旧角色数据不会被覆盖。"; }
        catch (CommunityRateLimitException) { ErrorText = "社区接口正在限流，请稍后再试；不会无限重试。"; }
        catch (Exception ex) { ErrorText = "社区数据加载失败：" + ex.Message; }
        finally { _refreshCancellation = null; IsBusy = false; }
    }

    private async Task<IReadOnlyList<CommunityPageResult>> LoadPagesAsync(CommunityRole role, CancellationToken ct)
    {
        var result = new List<CommunityPageResult>();
        if (SelectedPage?.Kind == CommunityPageKind.DailyNote)
        {
            var note = await _records.GetPageAsync(role, CommunityPageKind.DailyNote, "current", true, ct).ConfigureAwait(true);
            result.Add(note);
            return result;
        }
        foreach (var kind in SelectedPage is null ? Array.Empty<CommunityPageKind>() : new[] { SelectedPage.Kind })
            result.Add(await _records.GetPageAsync(role, kind, IsMonthlyPage(kind)
                ? DateTimeOffset.Now.ToString("yyyyMM") : "1", true, ct).ConfigureAwait(true));
        return result;
    }

    public static IReadOnlyList<CommunityPageKind> PageKindsForRoute(string route, string game) => route switch
    {
        "records-genshin" => new[] { CommunityPageKind.GenshinSpiralAbyss, CommunityPageKind.GenshinImaginariumTheater, CommunityPageKind.GenshinStygianOnslaught },
        "records-starrail" => new[] { CommunityPageKind.StarRailForgottenHall, CommunityPageKind.StarRailPureFiction, CommunityPageKind.StarRailApocalypticShadow, CommunityPageKind.StarRailChallengePeak, CommunityPageKind.StarRailSimulatedUniverse, CommunityPageKind.StarRailTrailblazeCalendar },
        "records-zzz" => new[] { CommunityPageKind.ZzzShiyuDefense, CommunityPageKind.ZzzDeadlyAssault },
        "records-monthly" when game == "genshin" => new[] { CommunityPageKind.GenshinTravelersDiary },
        "records-monthly" when game == "starrail" => new[] { CommunityPageKind.StarRailTrailblazeCalendar },
        "records-monthly" when game == "zzz" => new[] { CommunityPageKind.ZzzInterKnotMonthlyReport },
        _ => Array.Empty<CommunityPageKind>(),
    };
}
