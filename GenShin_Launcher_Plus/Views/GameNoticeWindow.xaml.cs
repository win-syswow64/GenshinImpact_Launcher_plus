using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace GenShin_Launcher_Plus.Views;

public partial class GameNoticeWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly string _url;
    private bool _closed;
    private bool _initializing;
    private bool _certificateError;
    private ulong _navigationId;

    public GameNoticeWindow(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            throw new ArgumentException("公告地址无效。", nameof(url));
        _url = parsed.AbsoluteUri;
        InitializeComponent();
        Loaded += async (_, _) => await InitializeAsync();
        Closed += (_, _) => { _closed = true; NoticeBrowser.Dispose(); };
    }

    private async Task InitializeAsync()
    {
        if (_initializing || _closed) return;
        _initializing = true;
        SetLoading();
        try
        {
            if (NoticeBrowser.CoreWebView2 == null)
            {
                var folder = Path.Combine(Service.Shell.UserDataLocation.Resolve(), "NoticeBrowser");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
                if (_closed) return;
                await NoticeBrowser.EnsureCoreWebView2Async(environment);
                if (_closed) return;
                var browser = NoticeBrowser.CoreWebView2;
                browser.Settings.IsWebMessageEnabled = false;
                browser.DownloadStarting += (_, args) => args.Cancel = true;
                browser.NavigationStarting += (_, args) =>
                {
                    if (!IsWebAddress(args.Uri)) { args.Cancel = true; return; }
                    _navigationId = args.NavigationId;
                    SetLoading();
                };
                browser.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (IsWebAddress(args.Uri)) browser.Navigate(args.Uri);
                };
                browser.ServerCertificateErrorDetected += (_, args) =>
                {
                    // Never grant an exception for an invalid server certificate.
                    args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                    _certificateError = true;
                    ShowError("公告网站的安全证书验证未通过。请检查系统时间和网络代理后重试。");
                };
                browser.NavigationCompleted += async (_, args) =>
                {
                    if (_closed || _certificateError || args.NavigationId != _navigationId) return;
                    if (args.IsSuccess) await CheckNoticeContentAsync(args.NavigationId);
                    else ShowError($"公告加载失败（{args.WebErrorStatus}），请检查网络后重试。");
                };
            }
            NoticeBrowser.CoreWebView2.Navigate(_url);
        }
        catch (Exception)
        {
            if (!_closed) ShowError("无法启动公告浏览器，请安装或修复 Microsoft Edge WebView2 Runtime 后重试。");
        }
        finally { _initializing = false; }
    }

    private async Task CheckNoticeContentAsync(ulong navigationId)
    {
        // The Honkai page can finish navigation even when its separate announcement
        // API fails, leaving an empty Vue shell. Do not report that as loaded.
        var source = NoticeBrowser.CoreWebView2.Source;
        bool checkContent = Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            uri.Host is "sdk.mihoyo.com" or "sdk.hoyoverse.com" &&
            uri.AbsolutePath == "/bh3/announcement/index.html";
        try
        {
            for (int attempt = 0; checkContent && attempt < 20; attempt++)
            {
                if (_closed || _certificateError || navigationId != _navigationId) return;
                var populated = await NoticeBrowser.ExecuteScriptAsync("Boolean(document.body && document.body.innerText.trim())");
                if (_closed || _certificateError || navigationId != _navigationId) return;
                if (populated == "true") { checkContent = false; break; }
                await Task.Delay(500);
            }
            if (_closed || _certificateError || navigationId != _navigationId) return;
            if (checkContent)
                ShowError("公告网页已打开，但公告内容暂未加载。请检查网络连接后重新加载，或稍后再试。");
            else LoadingOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            if (!_closed && !_certificateError && navigationId == _navigationId)
                ShowError("无法读取公告内容，请重新加载。");
        }
    }

    private void SetLoading()
    {
        _certificateError = false;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingProgress.Visibility = Visibility.Visible;
        RetryButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在加载游戏公告…";
    }

    private void ShowError(string message)
    {
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingProgress.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Visible;
        StatusText.Text = message;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await InitializeAsync();

    private static bool IsWebAddress(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";
}
