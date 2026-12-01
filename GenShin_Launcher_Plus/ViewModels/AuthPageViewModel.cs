using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed record AuthRegionOption(CommunityRegion Value, string DisplayName);

/// <summary>
/// View-model for the real auth feature.  The QR step intentionally opens the
/// official MiYouShe/HoYoLAB page, which is the supported place where the user
/// scans and confirms the login.  Manual credentials never become bindable
/// properties, so a password box can clear them immediately after submission.
/// </summary>
public sealed class AuthPageViewModel : ObservableObject
{
    private readonly CommunityAuthService _communityAuth;
    private readonly GameAuthCredentialStore _credentialStore;
    private readonly GameAuthTicketService _ticketService;
    private CommunityRegion _selectedRegion;
    private GameProfile? _selectedGame;
    private IReadOnlyList<CommunityAccount> _accounts = Array.Empty<CommunityAccount>();
    private string _statusText = "可通过官方页面扫码登录，也可以手动导入 stoken 与 cookie。";
    private string _errorText = string.Empty;
    private bool _isBusy;
    private ICommand? _backCommand;

    public AuthPageViewModel(
        CommunityAuthService communityAuth,
        GameAuthCredentialStore credentialStore,
        GameAuthTicketService ticketService,
        Func<GameBiz> activeBiz)
    {
        _communityAuth = communityAuth ?? throw new ArgumentNullException(nameof(communityAuth));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _ticketService = ticketService ?? throw new ArgumentNullException(nameof(ticketService));
        ArgumentNullException.ThrowIfNull(activeBiz);

        Regions = new[]
        {
            new AuthRegionOption(CommunityRegion.China, "国服 / 米游社"),
            new AuthRegionOption(CommunityRegion.Global, "国际服 / HoYoLAB"),
        };
        Games = GameProfiles.All.Where(game => GameAuthTicketService.SupportsGame(new GameBizParts($"{game.Id}_cn"))).ToList();

        var active = activeBiz();
        _selectedRegion = active.IsGlobalServer() ? CommunityRegion.Global : CommunityRegion.China;
        _selectedGame = Games.FirstOrDefault(x => string.Equals(x.Id, active.Game, StringComparison.OrdinalIgnoreCase));

        RemoveAccountCommand = new RelayCommand<CommunityAccount>(RemoveAccount);
        RefreshAccountsCommand = new RelayCommand(RefreshAccounts);
        ClearCredentialCommand = new RelayCommand(ClearCredential);
        RefreshAccounts();
    }

    public string Title => "扫码授权登录";
    public string Description => "在官方登录页完成扫码授权，或手动输入游戏 stoken 与社区 cookie。敏感凭据仅保存在本机 Windows 用户加密存储中。";
    public string ScanDescription => "点击后打开官方米游社 / HoYoLAB 登录页，二维码由官方页面展示并完成验证。";
    public string ManualDescription => "stoken 用于游戏启动授权；cookie 用于导入社区账号。两项可以单独提交。mid 可从 cookie 自动读取，也可以手动填写。";
    public string SecurityNotice => "不会在日志、状态文本或列表中显示 stoken 和 cookie；清空后会删除本机保存的 stoken。";

    public IReadOnlyList<AuthRegionOption> Regions { get; }
    public IReadOnlyList<GameProfile> Games { get; }
    public IReadOnlyList<CommunityAccount> Accounts
    {
        get => _accounts;
        private set => SetProperty(ref _accounts, value);
    }

    public AuthRegionOption SelectedRegionOption
    {
        get => Regions.First(x => x.Value == _selectedRegion);
        set
        {
            if (value is null || !SetProperty(ref _selectedRegion, value.Value)) return;
            OnPropertyChanged(nameof(SelectedRegion));
        }
    }

    public CommunityRegion SelectedRegion => _selectedRegion;

    public GameProfile? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!SetProperty(ref _selectedGame, value)) return;
            OnPropertyChanged(nameof(SelectedGameBiz));
        }
    }

    public string SelectedGameBiz => SelectedGame is null ? "未选择游戏" : $"{SelectedGame.DisplayName}（国服登录票据）";
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (SetProperty(ref _isBusy, value)) OnPropertyChanged(nameof(IsIdle)); }
    }
    public bool IsIdle => !IsBusy;

    public bool HasAccounts => Accounts.Count > 0;
    public bool HasStoredCredential => _credentialStore.HasCredential;
    public string StoredCredentialText
    {
        get
        {
            if (!_credentialStore.HasCredential) return "未保存 stoken";
            var updated = _credentialStore.LastUpdated;
            return updated is null
                ? "已保存 stoken（Windows 用户加密）"
                : $"已保存 stoken（{updated.Value.ToLocalTime():g} 更新，Windows 用户加密）";
        }
    }

    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }
    public ICommand RemoveAccountCommand { get; }
    public ICommand RefreshAccountsCommand { get; }
    public ICommand ClearCredentialCommand { get; }

    public void RefreshAccounts()
    {
        Accounts = _communityAuth.GetAccounts();
        OnPropertyChanged(nameof(HasAccounts));
    }

    public void BeginScanLogin()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = string.Empty;
        var session = _communityAuth.BeginLogin(SelectedRegion);
        try
        {
            var window = new Views.CommunityLoginWindow(_communityAuth, session)
            {
                Owner = Application.Current?.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            if (window.ShowDialog() == true && window.Account != null)
            {
                RefreshAccounts();
                StatusText = $"{window.Account.Nickname} 已完成官方扫码授权。";
            }
            else
            {
                StatusText = "扫码登录已取消或尚未完成。";
            }
        }
        catch (Exception)
        {
            StatusText = "无法打开官方登录页，请确认 Microsoft Edge WebView2 Runtime 已安装。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportManualAsync(
        string? stokenInput,
        string? midInput,
        string? cookieHeader,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        string stoken = stokenInput?.Trim() ?? string.Empty;
        string mid = midInput?.Trim() ?? string.Empty;
        string cookie = cookieHeader?.Trim() ?? string.Empty;
        bool hasStokenInput = !string.IsNullOrWhiteSpace(stoken) ||
            GameAuthCredentialParser.ReadCookieValue(cookie, "stoken_v2", "stoken") != null;
        if (!hasStokenInput && string.IsNullOrWhiteSpace(cookie))
        {
            ErrorText = "请至少填写 stoken 或 cookie。";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        var successes = new List<string>();
        var errors = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                try
                {
                    var account = await _communityAuth.ImportCookieAsync(SelectedRegion, cookie, cancellationToken).ConfigureAwait(true);
                    RefreshAccounts();
                    successes.Add($"社区账号 {account.Nickname} 已导入");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    errors.Add("cookie 导入已取消");
                }
                catch (Exception ex)
                {
                    errors.Add(DescribeImportFailure("cookie", ex));
                }
            }

            if (hasStokenInput)
            {
                if (!GameAuthCredentialParser.TryCreate(stoken, mid, cookie, out var credential, out var parseError))
                {
                    errors.Add(parseError);
                }
                else
                {
                    // Save a well-formed credential before the online ticket
                    // check, so a temporary network outage does not discard it.
                    bool saved = false;
                    try
                    {
                        _credentialStore.Save(credential);
                        saved = true;
                    }
                    catch (Exception)
                    {
                        errors.Add("stoken 无法写入本机加密存储");
                    }

                    if (saved)
                    {
                        OnPropertyChanged(nameof(HasStoredCredential));
                        OnPropertyChanged(nameof(StoredCredentialText));

                        try
                        {
                            if (SelectedGame is { } game)
                            {
                                await _ticketService.CreateAsync(new GameBizParts($"{game.Id}_cn"), credential, cancellationToken).ConfigureAwait(true);
                                successes.Add("stoken 已加密保存并验证成功");
                            }
                            else successes.Add("stoken 已加密保存");
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            errors.Add("stoken 已保存，但验证请求已取消");
                        }
                        catch (Exception ex)
                        {
                            // The credential remains available for the next launch;
                            // only the short-lived ticket is unavailable right now.
                            errors.Add(DescribeImportFailure("stoken", ex) + "；凭据仍已加密保存");
                        }
                    }
                }
            }

            StatusText = successes.Count > 0 ? string.Join("；", successes) + "。" : "没有完成新的授权。";
            ErrorText = string.Join("；", errors);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RemoveAccount(CommunityAccount? account)
    {
        if (account is null || !_communityAuth.RemoveAccount(account.Id)) return;
        RefreshAccounts();
        StatusText = "社区账号及其 cookie 已删除。";
    }

    private void ClearCredential()
    {
        _credentialStore.Clear();
        _ticketService.Cancel();
        OnPropertyChanged(nameof(HasStoredCredential));
        OnPropertyChanged(nameof(StoredCredentialText));
        StatusText = "已删除本机保存的 stoken。";
        ErrorText = string.Empty;
    }

    private static string DescribeImportFailure(string kind, Exception exception)
        => exception switch
        {
            CommunityCredentialExpiredException => $"{kind} 已过期或无效",
            CommunityRateLimitException => $"{kind} 服务当前限流",
            TimeoutException => $"{kind} 验证超时",
            OperationCanceledException => $"{kind} 验证已取消",
            _ => $"{kind} 验证失败，请检查内容和网络",
        };
}
