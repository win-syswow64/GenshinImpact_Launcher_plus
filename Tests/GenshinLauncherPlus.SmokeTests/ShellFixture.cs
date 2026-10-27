using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;

/// <summary>
/// Builds the launcher shell from the shipped MainWindow.xaml with a fixture data
/// context, so the UI previews exercise the real markup instead of a mock-up copy.
/// The fixture also captures WPF data-binding failures: rendering the shell with a
/// complete context must not produce a single failed binding path, which keeps the
/// XAML and the view model from drifting apart silently.
/// </summary>
internal static class ShellFixture
{
    public static readonly string[] Areas = { "home", "records", "tools" };

    private sealed class NoopCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }

    private sealed class ShellContext
    {
        private static readonly ICommand Noop = new NoopCommand();

        public string Title => "GenShin Launcher Plus";
        public string CurrentSection { get; init; } = "home";
        public object? CurrentPage { get; init; }
        public bool IsSidebarExpanded => true;
        public double SidebarWidth => 200;
        public double SidebarButtonWidth => 184;
        public string CurrentGameDisplayName => "原神";
        public string CurrentServerDisplay => "国服 · 官方";
        public string VersionStatusText => "当前版本 6.0 · 已是最新";
        public string ActiveAccountDisplay => "旅行者";
        public bool CanChangeGameSelection => true;

        public object languages { get; } = new
        {
            GameSettingsBtn = "游戏设置",
            MinimizeToolTip = "最小化",
            CloseToolTip = "关闭",
        };

        public object InstallService { get; } = new
        {
            ProgressText = "25%",
            ProgressPercent = 25.0,
            HasReusedResources = true,
            ReuseSummary = "已复用 128 个文件，减少下载 1.6 GB",
        };

        public object CurrentGameBanner { get; } = new
        {
            ImageUrl = "pack://application:,,,/GenShin_Launcher_Plus;component/Images/MainBackground.jpg",
        };

        public object PreviousGameBanner { get; } = new
        {
            ImageUrl = "pack://application:,,,/GenShin_Launcher_Plus;component/Images/MainBackground.jpg",
        };

        public int BannerTransitionParity => 0;
        public string GameBannerPosition => "1 / 4";
        public bool HasMultipleBanners => true;
        public string InstallStatusTitle => "正在预下载";
        public string InstallDetailText => "2.1 GB / 8.4 GB · 12 MB/s · 复用 128 个文件";
        public string InstallControlText => "暂停";
        public bool CanToggleInstallPause => true;
        public bool CanStopInstall => true;
        public bool CanVerifyGame => true;
        public bool CanRepairGame => true;
        public bool CanUninstallGame => true;
        public bool ShowProgressPanel => true;
        public bool ShowPreDownloadButton => true;
        public bool ShowGameNews => true;
        public bool ShowNewsStatus => false;
        public string NewsStatusText => "资讯读取失败，可重试。";
        public bool IsActivityNewsSelected => false;
        public bool IsAnnouncementNewsSelected => true;
        public bool IsInformationNewsSelected => false;
        public string ActionButtonText => "开始游戏";
        public bool ActionButtonEnabled => true;

        // Quick entry dock (collapsed by default) and the hero readouts.
        public bool IsQuickBarPinned => false;
        public string TotalPlayTimeText => "125.4 小时";
        public bool IsGameMenuOpen => false;

        public IReadOnlyList<object> AccountOptions { get; } = new[]
        {
            new { DisplayName = "旅行者", Uid = "100000001" },
            new { DisplayName = "备用账号", Uid = "100000002" },
        };
        public int SelectedAccountIndex => 0;

        public Visibility NavScreenshotsVisible => Visibility.Visible;
        public Visibility NavQQGroupVisible => Visibility.Visible;
        public Visibility NavAboutVisible => Visibility.Visible;
        public Visibility OverlayVisible { get; init; } = Visibility.Visible;

        public IReadOnlyList<string> ServerDisplayNames { get; } = new[] { "国服", "国际服", "B 服" };
        public int SelectedServerIndex => 0;
        public int SelectedGameIndex => 0;

        public IReadOnlyList<object> GameList { get; } = new[] { "genshin", "starrail", "zzz", "honkai3" }
            .Select(x => (object)new
            {
                DisplayName = x,
                IsInstalled = true,
                IconPath = $"pack://application:,,,/GenShin_Launcher_Plus;component/Images/{x}_icon.png",
            })
            .ToList();

        public IReadOnlyList<object> DisplayedGameNews { get; } = new[]
        {
            new { Title = "版本更新公告与活动说明", Date = "09-19" },
            new { Title = "新版本活动现已开启", Date = "09-18" },
            new { Title = "停服维护补偿通知", Date = "09-17" },
        };

        public ICommand ToggleSidebarCommand => Noop;
        public ICommand NavigateHomeCommand => Noop;
        public ICommand NavigateUsersCommand => Noop;
        public ICommand NavigateSettingsCommand => Noop;
        public ICommand NavigateLibraryCommand => Noop;
        public ICommand NavigateProgramSettingsCommand => Noop;
        public ICommand NavigateFeaturesCommand => Noop;
        public ICommand OpenImagesDirectoryCommand => Noop;
        public ICommand OpenQQGroupUrlCommand => Noop;
        public ICommand OpenAboutCommand => Noop;
        public ICommand MainMinimizedCommand => Noop;
        public ICommand MainMaximizedCommand => Noop;
        public ICommand ExitProgramCommand => Noop;
        public ICommand RunGameCommand => Noop;
        public ICommand OpenGameSettingsCommand => Noop;
        public ICommand OpenGameNoticeCommand => Noop;
        public ICommand PreDownloadCommand => Noop;
        public ICommand VerifyGameCommand => Noop;
        public ICommand RepairGameCommand => Noop;
        public ICommand UninstallGameCommand => Noop;
        public ICommand StopInstallCommand => Noop;
        public ICommand ToggleInstallPauseCommand => Noop;
        public ICommand PreviousGameBannerCommand => Noop;
        public ICommand NextGameBannerCommand => Noop;
        public ICommand OpenGameBannerCommand => Noop;
        public ICommand OpenGameNewsCommand => Noop;
        public ICommand RefreshGameNewsCommand => Noop;
        public ICommand SelectGameNewsCategoryCommand => Noop;
        public ICommand OpenFeatureCommand => Noop;
        public ICommand ToggleQuickBarPinCommand => Noop;
    }

    /// <summary>Detail of one failed binding found while rendering the shell.</summary>
    internal sealed record BindingFailure(string Path, string Message);

    /// <summary>
    /// Parses MainWindow.xaml exactly the way the preview harness does (no code-behind,
    /// no media handlers, source URIs rewritten to pack URIs) and binds the fixture.
    /// </summary>
    public static Window Create(string root, string area, int width, int height, out FrameworkElement page)
    {
        page = area == "home"
            ? ReadPage(root, "HomePage")
            : ReadPage(root, "FeatureHubPage");
        if (area != "home")
        {
            page.DataContext = new FeatureHubViewModel(
                new GameBiz("genshin_cn"), "原神", area == "records" ? "records" : "all", _ => { });
        }

        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "MainWindow.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        document.Root.Attribute("Icon")?.Remove();
        RelaxSelectionBindings(document);
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(x => x.Name.LocalName is "MouseLeftButtonDown" or "MediaOpened" or "MediaFailed" or "MediaEnded").ToList())
            attribute.Remove();
        foreach (var attribute in document.Descendants().Attributes("Source").Where(x => x.Value.StartsWith('/')).ToList())
            attribute.Value = "pack://application:,,,/GenShin_Launcher_Plus;component" + attribute.Value;

        var window = (Window)XamlReader.Parse(document.ToString());
        window.Width = width;
        window.Height = height;
        window.DataContext = new ShellContext
        {
            CurrentSection = area,
            CurrentPage = page,
            OverlayVisible = area == "home" ? Visibility.Collapsed : Visibility.Visible,
        };
        return window;
    }

    /// <summary>Lays out and renders one shell frame, collecting binding failures.</summary>
    public static IReadOnlyList<BindingFailure> Render(
        string root, string area, int width, int height, Action<FrameworkElement>? inspect = null)
    {
        var failures = new List<BindingFailure>();
        var listener = new BindingTraceListener(failures);
        var previous = PresentationTraceSources.DataBindingSource.Listeners
            .Cast<TraceListener>().ToList();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Clear();
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        Window? window = null;
        try
        {
            window = Create(root, area, width, height, out var page);
            var visual = (FrameworkElement)window.Content;
            visual.Measure(new Size(width, height));
            visual.Arrange(new Rect(0, 0, width, height));
            visual.UpdateLayout();
            // Let the dispatcher finish queued binding work before reading the trace.
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            inspect?.Invoke(visual);
        }
        finally
        {
            var source = PresentationTraceSources.DataBindingSource;
            source.Listeners.Clear();
            foreach (var item in previous) source.Listeners.Add(item);
            if (window is not null)
            {
                window.Content = null;
                window.Close();
            }
        }

        return failures;
    }

    /// <summary>Same fixture, but only for the pages rendered on their own.</summary>
    public static FrameworkElement ReadPage(string root, string name)
    {
        var doc = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", name + ".xaml"));
        doc.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        RelaxSelectionBindings(doc);
        return (FrameworkElement)XamlReader.Parse(doc.ToString());
    }

    /// <summary>
    /// Selector selection properties bind two-way by default. The fixture is a read-only
    /// snapshot of the view model, so every selection binding is rendered one-way — the
    /// real view model keeps the two-way behaviour the launcher needs.
    /// </summary>
    private static void RelaxSelectionBindings(XDocument document)
    {
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(x => x.Name.LocalName is "SelectedIndex" or "SelectedItem" or "SelectedValue" or "SelectedValuePath"))
            if (attribute.Value.StartsWith("{Binding", StringComparison.Ordinal) &&
                attribute.Value.EndsWith("}", StringComparison.Ordinal) &&
                !attribute.Value.Contains("Mode=", StringComparison.Ordinal))
                attribute.Value = attribute.Value[..^1] + ", Mode=OneWay}";
    }

    /// <summary>Formats binding failures as one line per distinct binding path.</summary>
    public static string Describe(IReadOnlyList<BindingFailure> failures) =>
        string.Join(Environment.NewLine, failures
            .GroupBy(x => x.Path + "|" + x.Message)
            .Select(x => "  " + x.Key)
            .OrderBy(x => x, StringComparer.Ordinal));

    private sealed class BindingTraceListener : TraceListener
    {
        private readonly List<BindingFailure> _failures;
        private readonly StringBuilder _pending = new();

        public BindingTraceListener(List<BindingFailure> failures) => _failures = failures;

        public override void Write(string? message) => _pending.Append(message);

        public override void WriteLine(string? message)
        {
            _pending.Append(message);
            string line = _pending.ToString();
            _pending.Clear();
            if (!line.Contains("BindingExpression", StringComparison.Ordinal)) return;
            string path = line.Contains("path error", StringComparison.Ordinal)
                ? line[(line.IndexOf("path error", StringComparison.Ordinal))..]
                : line;
            _failures.Add(new BindingFailure(path.Trim(), line.Trim()));
        }
    }
}
