using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GenShin_Launcher_Plus.Service.Community;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GenShin_Launcher_Plus.Views;

/// <summary>Credentials come from the embedded official browser cookie jar, never a textbox or script message.</summary>
public sealed class CommunityLoginWindow : Window
{
    private readonly CommunityAuthService _auth;
    private readonly CommunityLoginSession _session;
    private readonly WebView2 _browser = new();
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
    private readonly Button _complete = new() { Content = "已完成官方登录，验证账号", Margin = new Thickness(8), Padding = new Thickness(12, 6, 12, 6), IsEnabled = false };
    private readonly CancellationTokenSource _closed = new();
    public CommunityAccount? Account { get; private set; }

    public CommunityLoginWindow(CommunityAuthService auth, CommunityLoginSession session)
    {
        _auth = auth; _session = session;
        Title = session.Region == CommunityRegion.China ? "米游社登录" : "HoYoLAB 登录";
        Width = Math.Min(1000, SystemParameters.WorkArea.Width);
        Height = Math.Min(750, SystemParameters.WorkArea.Height);
        MinWidth = 480; MinHeight = 360;
        Background = new SolidColorBrush(Color.FromRgb(18, 23, 37));
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Keep the native browser surface separate from the opaque themed footer.
        var footerContent = new StackPanel();
        _message.Foreground = Brushes.White;
        _message.Text = "正在打开官方登录页面…";
        _complete.MinHeight = 42;
        _complete.HorizontalAlignment = HorizontalAlignment.Right;
        _complete.Foreground = Brushes.White;
        _complete.Background = new SolidColorBrush(Color.FromRgb(208, 49, 137));
        if (TryFindResource("PrimaryButton") is Style primaryButton) _complete.Style = primaryButton;
        System.Windows.Automation.AutomationProperties.SetName(_complete, "已完成官方登录，验证账号");
        footerContent.Children.Add(_message); footerContent.Children.Add(_complete);
        var footer = new Border { Background = Background, Padding = new Thickness(8), Child = footerContent };
        Grid.SetRow(footer, 1);
        panel.Children.Add(_browser); panel.Children.Add(footer);
        Content = panel;
        _complete.Click += Complete;
        Loaded += Initialize;
        Closed += (_, _) =>
        {
            _closed.Cancel();
            if (Account == null) _auth.CancelLogin(_session.Id);
            try { _browser.CoreWebView2?.CookieManager.DeleteAllCookies(); } catch { }
            _browser.Dispose();
        };
    }

    private async void Initialize(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.Combine(Service.Shell.UserDataLocation.Resolve(), "Community", "LoginBrowser", _session.Id);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (_closed.IsCancellationRequested) return;
            await _browser.EnsureCoreWebView2Async(environment);
            if (_closed.IsCancellationRequested) return;
            _browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _browser.CoreWebView2.Settings.IsWebMessageEnabled = false;
            _browser.CoreWebView2.DownloadStarting += (_, args) => args.Cancel = true;
            _browser.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && IsLoginHost(uri))
                    _browser.CoreWebView2.Navigate(uri.AbsoluteUri);
            };
            _browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || !IsLoginHost(uri))
                { args.Cancel = true; _message.Text = "已阻止非官方登录页面。"; }
            };
            _browser.Source = _session.LoginUri;
            _complete.IsEnabled = true;
            _message.Text = "请完成官方登录和验证码，再点击下方按钮验证账号。";
        }
        catch (Exception)
        {
            _message.Text = "无法启动登录浏览器。请安装或修复 Microsoft Edge WebView2 Runtime 后重试。";
        }
    }

    private bool IsLoginHost(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host;
        return _session.Region == CommunityRegion.China
            ? host == "miyoushe.com" || host.EndsWith(".miyoushe.com", StringComparison.OrdinalIgnoreCase)
              || host == "mihoyo.com" || host.EndsWith(".mihoyo.com", StringComparison.OrdinalIgnoreCase)
            : host == "hoyolab.com" || host.EndsWith(".hoyolab.com", StringComparison.OrdinalIgnoreCase)
              || host == "hoyoverse.com" || host.EndsWith(".hoyoverse.com", StringComparison.OrdinalIgnoreCase);
    }

    private async void Complete(object sender, RoutedEventArgs e)
    {
        _complete.IsEnabled = false;
        try
        {
            var cookies = await _browser.CoreWebView2.CookieManager.GetCookiesAsync(
                "https://" + CommunityAuthService.GetHost(_session.Region) + "/");
            var header = string.Join("; ", cookies.Select(x => x.Name + "=" + x.Value));
            var account = await _auth.CompleteLoginAsync(_session.Id, header, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            Account = account;
            DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { _message.Text = "尚未验证成功，请确认已完成官方登录；会话过期时请关闭窗口重新登录。"; }
        finally { if (!_closed.IsCancellationRequested) _complete.IsEnabled = true; }
    }
}
