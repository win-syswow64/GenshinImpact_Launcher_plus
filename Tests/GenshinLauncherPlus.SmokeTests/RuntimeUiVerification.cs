using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

// Run from a separate copy of the verification binaries with empty Config/UserData.
// Uses compiled pages, production constructors and actual commands, without starting
// global hotkeys/tray services or invoking game/account/system mutation actions.
internal static class RuntimeUiVerification
{
    private sealed class BindingLog : TraceListener
    {
        public List<string> Errors { get; } = new();
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message);
        }
    }
    private sealed record Result(string Route, int Width, bool Passed, string[] Errors);
    private sealed class RegistryRestoreProbe : GenShin_Launcher_Plus.Service.IService.IRegistryService
    {
        public int Restores { get; private set; }
        public string? GetFromRegistry(string name, string port, bool isSaveGameConfig) => null;
        public void SetToRegistry(string name) => Restores++;
    }
    public static int Run(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var results = new List<Result>();
        Exception? fatal = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                // The launcher is hosted by a separate verification entry assembly.
                // WPF locks its public ResourceAssembly setter after entry-point
                // discovery, so mirror the launcher's normal resource scope here.
                typeof(Application).GetField("_resourceAssembly", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(null, typeof(GenShin_Launcher_Plus.App).Assembly);
                var app = new GenShin_Launcher_Plus.App(initializeRuntimeServices: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // This host constructs its own window. Prevent App.xaml from opening
                // a second shell when the dispatcher processes application startup.
                typeof(Application).GetField("_startupUri", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(app, null);
                var log = new BindingLog();
                PresentationTraceSources.Refresh();
                PresentationTraceSources.DataBindingSource.Listeners.Add(log);
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                var window = new GenShin_Launcher_Plus.MainWindow();
                app.MainWindow = window;
                var visual = (FrameworkElement)window.Content;
                void Render(string route, int width, int height, Action navigate)
                {
                    log.Errors.Clear();
                    try
                    {
                        navigate();
                        if (window.ViewModel.CurrentPage is FrameworkElement page)
                            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                        window.Width = width; window.Height = height;
                        visual.Measure(new Size(width, height));
                        visual.Arrange(new Rect(0, 0, width, height));
                        visual.UpdateLayout();
                        Pump();
                        visual.UpdateLayout();
                        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var file = File.Create(Path.Combine(output, $"{route}-{width}.png"));
                        encoder.Save(file);
                    }
                    catch (Exception ex) { log.Errors.Add(ex.ToString()); }
                    var errors = log.Errors.Distinct().ToArray();
                    results.Add(new(route, width, errors.Length == 0, errors));
                    Console.WriteLine($"UI {route} {width}: {(errors.Length == 0 ? "PASS" : "FAIL")} ({errors.Length} errors)");
                    Save();
                }
                // Let the initial home page attach and resolve its ancestor bindings
                // before navigating away from it.
                Render("startup", 1280, 800, () => { });
                VerifyStateAndAccounts(window, results);
                VerifyDownloadInteraction(window, output, results);
                VerifyGameNewsInteraction(window, results);
                VerifyAccountAndGallery(window, output, results);
                VerifyWishDashboard(output, results);
                VerifyPlayTimeStatistics(window, output, results);
                VerifyBeyondDashboard(output, results);
                VerifyGameSettingsDialog(results);
                VerifyArchiveAndAuthInteractions(results);
                VerifyCommunityImport(window, output, results);
                Save();
                foreach (var feature in LauncherFeatureCatalog.All.Where(x => x.IsAvailable))
                {
                    foreach (var (width, height) in new[] { (980, 620), (1280, 800) })
                        Render(feature.Id, width, height, () => window.ViewModel.OpenFeatureCommand.Execute(feature.Destination));
                }
                Render("tools", 1280, 800, () => window.ViewModel.NavigateFeaturesCommand.Execute("all"));
                var community = (GenShin_Launcher_Plus.Views.CommunityRecordsPage)window.ViewModel.CurrentPage!;
                var recordsVm = (CommunityRecordsViewModel)community.DataContext;
                var recordNavigation = (ListBox)community.FindName("RecordNavigation");
                var interactionErrors = new List<string>();
                if (recordsVm.Pages.Count != 5 || recordsVm.Pages.Any(x => x.Kind.ToString().StartsWith("StarRail") || x.Kind.ToString().StartsWith("Zzz")))
                    interactionErrors.Add("Community navigation contains unrelated or duplicate functions");
                recordNavigation.SelectedIndex = recordsVm.Pages.Count - 1;
                Pump(); community.UpdateLayout();
                if (recordsVm.SelectedPage?.Kind != GenShin_Launcher_Plus.Service.Community.CommunityPageKind.DailyNote)
                    interactionErrors.Add("Note navigation did not update the bound page");
                if (Descendants(window).OfType<Button>().Any(x => x.ToolTip as string == "功能与工具" && x.IsVisible))
                    interactionErrors.Add("Duplicate catalog entry remains visible");
                var beyondButton = (Button)window.FindName("SidebarBeyondButton");
                ((IInvokeProvider)new ButtonAutomationPeer(beyondButton).GetPattern(PatternInterface.Invoke)).Invoke();
                Pump();
                if (window.ViewModel.CurrentPage is not GenShin_Launcher_Plus.Views.BeyondPage || window.ViewModel.CurrentSection != "beyond")
                    interactionErrors.Add("Dedicated Beyond navigation did not select its own section");
                results.Add(new("records-and-beyond-navigation", 1280, interactionErrors.Count == 0, interactionErrors.ToArray()));
                Save();
                window.RequestExit(); window.Close();
                app.Shutdown();
            }
            catch (Exception ex) { fatal = ex; }
        });
        void Save() => File.WriteAllText(Path.Combine(output, "runtime-ui.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (fatal != null) { Console.Error.WriteLine(fatal); return 1; }
        return results.Any(x => !x.Passed) ? 1 : 0;
    }
    private static void VerifyGameNewsInteraction(GenShin_Launcher_Plus.MainWindow window, List<Result> results)
    {
        void Check(string name, bool value) => results.Add(new(name, 1280, value, value ? Array.Empty<string>() : new[] { name }));
        var vm = window.ViewModel;
        var data = GenShin_Launcher_Plus.App.Current.DataModel;
        string biz = data.ActiveGameBiz;
        bool original = data.GetShowGameAnnouncement(biz);
        bool wasVisible = window.IsVisible;
        if (!wasVisible) { window.Show(); Pump(); }
        data.SetShowGameAnnouncement(biz, true);
        var dialog = new GenShin_Launcher_Plus.Views.GameSettingsWindow { Owner = window };
        try
        {
            data.SetShowGameAnnouncement(biz, true);
            vm.NavigateHome(); Pump(); window.UpdateLayout();
            var home = (GenShin_Launcher_Plus.Views.HomePage)vm.CurrentPage!;
            var card = (Border)home.FindName("GameNewsCard");
            var news = new GenShin_Launcher_Plus.Models.HoYoPlay.GameLauncherContent {
                Banners = new() { new(), new() },
                News = new() { new() { Title = "Fixture", Category = "公告", Link = "https://www.mihoyo.com/" } } };
            var refresh = vm.RefreshGameNewsAsync((_, _) => Task.FromResult(news));
            var timeout = Stopwatch.StartNew();
            while (!refresh.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(5)) Pump();
            refresh.GetAwaiter().GetResult(); Pump();
            window.Width = 980; window.Height = 620; window.UpdateLayout(); Pump();
            var arrows = Descendants(card).OfType<Button>().Where(x => x.ToolTip as string is "上一张资讯图片" or "下一张资讯图片").ToArray();
            Check("news-card-and-arrows-use-compact-height", card.ActualHeight == 266 && arrows.Length == 2 && arrows.All(x => x.ActualWidth == 28 && x.ActualHeight == 28));
            Check("news-card-remains-inside-home-at-minimum-size", card.TranslatePoint(new Point(0, card.ActualHeight), home).Y <= home.ActualHeight);
            Check("news-refresh-does-not-open-game-notice-window", vm.AnnouncementNews.Count == 1 && !Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.GameNoticeWindow>().Any());
            dialog.Show(); Pump();
            var toggle = Descendants(dialog).OfType<CheckBox>().Single(x => x.Content as string == "\u6e38\u620f\u8d44\u8baf\u5f00\u5173");
            toggle.IsChecked = false; Pump();
            Check("game-news-toggle-hides-home-card-immediately", !vm.ShowGameNews && card.Visibility == Visibility.Collapsed);
            toggle.IsChecked = true; Pump();
            Check("game-news-toggle-restores-home-card-without-popup", vm.ShowGameNews && card.Visibility == Visibility.Visible && !Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.GameNoticeWindow>().Any());
            dialog.Close();
            var button = (Button)home.FindName("OpenGameNoticeButton");
            Check("home-notice-button-uses-manual-notice-command", ReferenceEquals(button.Command, vm.OpenGameNoticeCommand));
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            var notice = Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.GameNoticeWindow>().SingleOrDefault();
            Check("home-notice-button-opens-owned-window", notice is { IsVisible: true } && ReferenceEquals(notice.Owner, window));
            notice?.Close();
            data.SetShowGameAnnouncement(biz, false);
            refresh = vm.RefreshGameNewsAsync((_, _) => Task.FromResult(news));
            while (!refresh.IsCompleted) Pump();
            refresh.GetAwaiter().GetResult(); Pump();
            Check("news-disabled-refresh-never-opens-notice", !Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.GameNoticeWindow>().Any());
        }
        finally
        {
            dialog.Close();
            foreach (var notice in Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.GameNoticeWindow>().ToArray()) notice.Close();
            data.SetShowGameAnnouncement(biz, original);
            vm.RefreshGameSelector(reloadBackground: false);
            if (!wasVisible) window.Hide();
        }
    }

    private static void VerifyAccountAndGallery(GenShin_Launcher_Plus.MainWindow window, string output, List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 1280, passed, passed ? Array.Empty<string>() : new[] { name }));
        var vm = window.ViewModel;
        vm.NavigateHome(); Pump();
        var home = (GenShin_Launcher_Plus.Views.HomePage)vm.CurrentPage!;
        Check("home-shows-hours-minutes-without-account-placeholders", System.Text.RegularExpressions.Regex.IsMatch(vm.TotalPlayTimeText, @"^\d+h\d+m$") && !Descendants(home).OfType<TextBlock>().Any(x => x.Text is "累计游戏时长" or "游戏账号" or "选择已保存账号"));
        var edit = (Button)home.FindName("AccountInfoButton");
        var switchButton = Descendants(home).OfType<Button>().Single(x => ReferenceEquals(x.Command, vm.ApplySelectedGameAccountCommand));
        Check("account-edit-and-switch-buttons-share-background", Equals(edit.Background, switchButton.Background));
        ((IInvokeProvider)new ButtonAutomationPeer(edit).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
        var popup = (System.Windows.Controls.Primitives.Popup)home.FindName("AccountInfoPopup");
        var panel = (Border)home.FindName("AccountInfoPanel");
        Check("account-pencil-opens-information-flyout", popup.IsOpen && panel.DataContext is AccountInfoViewModel);
        string root = Path.Combine(output, "account-editor-fixture");
        Directory.CreateDirectory(root);
        foreach (var file in Directory.GetFiles(root)) File.Delete(file);
        var editor = new AccountInfoViewModel("genshin_cn", null, root, () => "genshin_cn",
            _ => "{\"MIHOYOSDK_ADL_PROD\":\"fixture\",\"GameBiz\":\"genshin_cn\"}", () => { });
        panel.DataContext = editor; Pump();
        var fields = Descendants(panel).OfType<TextBox>().ToArray();
        fields[0].Text = "UI fixture"; fields[1].Text = "123456789"; Pump();
        var actions = Descendants(panel).OfType<Button>().ToArray();
        actions[0].Command.Execute(null); Pump();
        Check("account-flyout-fields-save-through-binding", Directory.GetFiles(root).Length == 1 && editor.Nickname == "UI fixture" && editor.Uid == "123456789");
        actions[1].Command.Execute(null); Pump();
        Check("account-flyout-delete-clears-saved-file", Directory.GetFiles(root).Length == 0 && !actions[1].IsEnabled);
        popup.IsOpen = false;
        var sidebar = Descendants((DependencyObject)window.Content).OfType<Button>().ToArray();
        Check("sidebar-removes-install-and-account-management-icons", !sidebar.Any(x => System.Windows.Automation.AutomationProperties.GetName(x) is "安装与设置" or "账号管理" or "当前账号" || ReferenceEquals(x.Command, vm.NavigateUsersCommand)));
        var galleryButton = (Button)window.FindName("SidebarScreenshotButton");
        Check("sidebar-always-exposes-screenshot-gallery", galleryButton.Visibility == Visibility.Visible);
        galleryButton.Command.Execute(null); Pump();
        Check("sidebar-screenshot-entry-opens-gallery", vm.CurrentPage is GenShin_Launcher_Plus.Views.ScreenshotsPage);
        var gallery = (GenShin_Launcher_Plus.Views.ScreenshotsPage)vm.CurrentPage!;
        var galleryVm = (ScreenshotsPageViewModel)gallery.DataContext;
        string pictures = Path.Combine(output, "gallery-fixture");
        Directory.CreateDirectory(pictures);
        var sample = BitmapFrame.Create(new Uri("pack://application:,,,/GenShin_Launcher_Plus;component/Images/MainBackground.jpg"));
        for (int i = 0; i < 3; i++)
        {
            string path = Path.Combine(pictures, $"sample-{i}.jpg");
            var encoder = new JpegBitmapEncoder(); encoder.Frames.Add(sample);
            using (var file = File.Create(path)) encoder.Save(file);
            File.SetLastWriteTime(path, new DateTime(2026, 10, 4).AddDays(-i / 2));
        }
        var loading = galleryVm.LoadScreenshotsAsync(pictures);
        while (!loading.IsCompleted) Pump();
        loading.GetAwaiter().GetResult(); gallery.UpdateLayout(); galleryVm.UpdateVisibleRange(0, galleryVm.Groups.Count);
        var wait = Stopwatch.StartNew();
        while (galleryVm.AllItems.Any(x => x.Thumbnail is null) && wait.Elapsed < TimeSpan.FromSeconds(5)) Pump();
        Check("gallery-groups-real-images-by-date-and-loads-thumbnails", galleryVm.Groups.Count == 2 && galleryVm.ItemCount == 3 && galleryVm.AllItems.All(x => x.Thumbnail != null));
        var rendered = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        rendered.Render((Visual)window.Content);
        var preview = new PngBitmapEncoder(); preview.Frames.Add(BitmapFrame.Create(rendered));
        using (var file = File.Create(Path.Combine(output, "gallery-fixture-preview.png"))) preview.Save(file);
        var multi = Descendants(gallery).OfType<System.Windows.Controls.Primitives.ToggleButton>()
            .Single(x => System.Windows.Automation.AutomationProperties.GetName(x) == "截图多选");
        multi.IsChecked = true; Pump();
        Check("gallery-multiselect-control-updates-state", galleryVm.IsMultiSelect);
        galleryVm.AllItems[0].IsSelected = true; galleryVm.NotifySelectionChanged();
        multi.IsChecked = false; Pump();
        Check("gallery-leaving-multiselect-clears-selections", !galleryVm.IsMultiSelect && galleryVm.SelectedCount == 0);
        var thumbnail = Descendants(gallery).OfType<Border>().First(x => x.DataContext is ScreenshotItem && x.Width == 206);
        thumbnail.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        Pump(); gallery.UpdateLayout();
        var viewport = (ScrollViewer)gallery.FindName("ViewerViewport");
        var info = (StackPanel)gallery.FindName("OverlayInfo");
        var toolbar = (StackPanel)((TextBlock)gallery.FindName("ZoomText")).Parent;
        Check("screenshot-preview-reserves-separate-toolbar-image-and-info-rows", viewport.ActualHeight > 0 && viewport.TranslatePoint(new Point(), gallery).Y >= toolbar.TranslatePoint(new Point(0, toolbar.ActualHeight), gallery).Y && info.TranslatePoint(new Point(), gallery).Y >= viewport.TranslatePoint(new Point(0, viewport.ActualHeight), gallery).Y);
        var imagePreview = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); imagePreview.Render((Visual)window.Content);
        var imageEncoder = new PngBitmapEncoder(); imageEncoder.Frames.Add(BitmapFrame.Create(imagePreview));
        using (var file = File.Create(Path.Combine(output, "screenshot-preview-layout.png"))) imageEncoder.Save(file);
        var closePreview = (Button)gallery.FindName("ViewerCloseButton");
        ((IInvokeProvider)new ButtonAutomationPeer(closePreview).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
        Check("screenshot-preview-close-button-closes-overlay", ((Border)gallery.FindName("ImageOverlay")).Visibility == Visibility.Collapsed);
        vm.NavigateHome(); Pump();
    }

    private static void VerifyPlayTimeStatistics(GenShin_Launcher_Plus.MainWindow owner, string output, List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 980, passed, passed ? Array.Empty<string>() : new[] { name }));
        owner.ViewModel.NavigateHome(); Pump(); owner.UpdateLayout();
        var home = owner.ViewModel.CurrentPage;
        var timeButton = Descendants((DependencyObject)home!).OfType<Button>().Single(x => x.Command == owner.ViewModel.OpenPlayTimeStatisticsCommand);
        owner.Dispatcher.BeginInvoke(new Action(() =>
        {
            var modal = Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.PlayTimeStatisticsWindow>().Single();
            try
            {
                Check("home-time-button-opens-owned-statistics-modal", modal.Owner == owner && modal.IsVisible && ReferenceEquals(home, owner.ViewModel.CurrentPage));
                ((IInvokeProvider)new ButtonAutomationPeer((Button)modal.FindName("CloseButton")).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            finally { if (modal.IsVisible) modal.Close(); }
        }), DispatcherPriority.ApplicationIdle);
        ((IInvokeProvider)new ButtonAutomationPeer(timeButton).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
        Check("closing-statistics-restores-the-same-home-page", ReferenceEquals(home, owner.ViewModel.CurrentPage) && !Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.PlayTimeStatisticsWindow>().Any());
        var root = Path.Combine(output, "time-statistics-fixture");
        var service = new GenShin_Launcher_Plus.Service.Library.PlayTimeService(root);
        var now = DateTimeOffset.Now;
        service.ImportSessions(Enumerable.Range(0, 180).Select(i => new GenShin_Launcher_Plus.Service.Library.PlaySession("genshin_cn", i + 1, now.AddDays(-i).AddHours(-5), now.AddDays(-i).AddHours(-5).AddMinutes((i * 17) % 130 + 20), true)));
        var model = new PlayTimeStatisticsViewModel(new GameBiz("genshin_cn"), service);
        var fixture = new GenShin_Launcher_Plus.Views.PlayTimeStatisticsWindow(model);
        var bindingLog = new BindingLog(); PresentationTraceSources.DataBindingSource.Listeners.Add(bindingLog);
        try
        {
            fixture.Show();
            var timer = Stopwatch.StartNew();
            while (model.Summary[0].Value == "0h0m" && timer.Elapsed < TimeSpan.FromSeconds(5)) Pump();
            foreach (var width in new[] { 920, 1008 })
            {
                fixture.Width = width; fixture.Height = 560; Pump(); fixture.UpdateLayout();
                var cards = (ItemsControl)fixture.FindName("SummaryCards");
                Check("time-statistics-six-cards-fit-" + width, cards.Items.Count == 6 && Descendants(cards).OfType<TextBlock>().Where(x => x.FontSize == 18).All(x =>
                {
                    var text = new FormattedText(x.Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(x.FontFamily, x.FontStyle, x.FontWeight, x.FontStretch), x.FontSize, Brushes.White, VisualTreeHelper.GetDpi(x).PixelsPerDip);
                    return x.ActualHeight + 1 >= text.Height && x.ActualWidth + 1 >= text.Width && x.TranslatePoint(new Point(0, x.ActualHeight), cards).Y <= cards.ActualHeight;
                }));
                var image = new RenderTargetBitmap(width, 560, 96, 96, PixelFormats.Pbgra32); image.Render(fixture);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(output, "time-statistics-" + width + ".png")); encoder.Save(file);
            }
            var chart = (GenShin_Launcher_Plus.Controls.PlayTimeChart)fixture.FindName("DurationChart");
            Check("time-statistics-default-daily-chart-and-annual-heatmap-bind", chart.Points?.Count == 15 && model.HeatmapWeeks.Count == 52);
            ((RadioButton)fixture.FindName("RangeWeeks")).IsChecked = true; Pump();
            Check("time-statistics-week-tab-updates-chart-and-total", chart.Points?.Count == 12 && model.IsWeeks && !model.IsDays && model.RangeTotal.Contains("h"));
            ((RadioButton)fixture.FindName("RangeMonths")).IsChecked = true; Pump();
            Check("time-statistics-month-tab-updates-chart", chart.Points?.Count == 12 && model.IsMonths && chart.Points.Last().Label.Contains("-"));
            Check("time-statistics-bindings-have-no-errors", bindingLog.Errors.Count == 0 && model.ErrorText == "");
            ((IInvokeProvider)new ButtonAutomationPeer((Button)fixture.FindName("CloseButton")).GetPattern(PatternInterface.Invoke)).Invoke();
            Pump(); Check("time-statistics-close-button-dismisses-the-window", !fixture.IsVisible);
        }
        finally { if (fixture.IsVisible) fixture.Close(); PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingLog); }
    }

    private static void VerifyBeyondDashboard(string output, List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 980, passed, passed ? Array.Empty<string>() : new[] { name }));
        var root = Path.Combine(output, "beyond-fixture"); Directory.CreateDirectory(root);
        var archive = new GenShin_Launcher_Plus.Service.Library.GachaArchiveService(Path.Combine(root, "gacha.json"));
        var rows = new List<GenShin_Launcher_Plus.Service.Library.GachaRow>();
        foreach (var pool in new[] { "1000", "2000" })
        for (int i = 1; i <= 100; i++)
        {
            var rank = i % 40 == 0 ? (pool == "1000" ? "4" : "5") : "3";
            rows.Add(new("hk4e_ugc", "10001", 8, new Newtonsoft.Json.Linq.JObject {
                ["id"] = pool + i.ToString("D4"), ["uid"] = "10001", ["op_gacha_type"] = pool,
                ["rank_type"] = rank, ["item_name"] = "Outfit " + rank, ["item_id"] = pool + rank,
                ["time"] = DateTime.Now.AddHours(i - 100).ToString("yyyy-MM-dd HH:mm:ss") }));
        }
        archive.Merge(rows);
        var vm = new BeyondViewModel(() => new GameBiz("genshin_cn"), archive, new GenShin_Launcher_Plus.Service.Library.GenshinBeyondGachaService());
        var page = new GenShin_Launcher_Plus.Views.BeyondPage { DataContext = vm };
        var fixture = new Window { Width = 980, Height = 620, Content = page, Title = "Beyond dashboard verification" };
        var bindingLog = new BindingLog(); PresentationTraceSources.DataBindingSource.Listeners.Add(bindingLog);
        try
        {
            fixture.Show(); Pump(); fixture.UpdateLayout();
            Check("beyond-shared-pool-template-binds-without-errors", bindingLog.Errors.Count == 0 && vm.Cards.Count == 2 && Descendants(page).OfType<TextBlock>().Any(x => x.Text == vm.Cards[0].Name));
            var bitmap = new RenderTargetBitmap(980, 620, 96, 96, PixelFormats.Pbgra32); bitmap.Render(fixture);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine(output, "beyond-dashboard-fixture.png"))) encoder.Save(file);
            var tabs = Descendants(page).OfType<System.Windows.Controls.Primitives.ToggleButton>().Where(x => x.DataContext == vm.Cards[0]).ToList();
            tabs.Single(x => x.Content as string == "3\u2605").IsChecked = true; Pump();
            Check("beyond-standard-rarity-tab-uses-three-star-history", !vm.Cards[0].ShowHighest && vm.Cards[0].History.Count == 98);
            var inventory = (System.Windows.Controls.Primitives.ToggleButton)page.FindName("InventoryAnchor");
            inventory.IsChecked = true; Pump();
            Check("beyond-item-summary-opens-from-bound-toolbar", vm.IsInventoryOpen && vm.ItemSummary.Sum(x => x.Count) == 200);
            inventory.IsChecked = false; Pump();
            fixture.Activate();
            vm.UpdateRecordsCommand.Execute(null); Pump();
            Check("beyond-update-without-link-opens-settings", vm.IsSettingsOpen && ((System.Windows.Controls.Primitives.Popup)page.FindName("SettingsPopup")).IsOpen);
            var popup = (System.Windows.Controls.Primitives.Popup)page.FindName("SettingsPopup");
            var textbox = Descendants(popup.Child).OfType<TextBox>().Single();
            const string url = "https://webstatic.mihoyo.com/hk4e/event/e20250716gacha/index.html?authkey=fixture&region=prod_gf_cn#/log";
            textbox.Text = url; textbox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource(); Pump();
            Check("beyond-settings-link-is-bound-to-dedicated-sync", vm.Link == url && Descendants(popup.Child).OfType<Button>().Any(x => x.Command == vm.SyncCommand));
            vm.IsSettingsOpen = false;
            Check("beyond-popup-and-dashboard-bindings-remain-clean", bindingLog.Errors.Count == 0);
        }
        finally { vm.IsSettingsOpen = vm.IsInventoryOpen = vm.IsUpdateMenuOpen = false; vm.Cancel(); fixture.Close(); PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingLog); }
    }

    private static void VerifyWishDashboard(string output, List<Result> results)
    {
        var bindingLog = new BindingLog();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingLog);
        void Check(string name, bool passed) => results.Add(new(name, 1186, passed, passed ? Array.Empty<string>() : new[] { name }));
        var root = Path.Combine(output, "wish-fixture"); Directory.CreateDirectory(root);
        var archive = new GenShin_Launcher_Plus.Service.Library.GachaArchiveService(Path.Combine(root, "gacha.json"));
        var rows = new List<GenShin_Launcher_Plus.Service.Library.GachaRow>();
        foreach (string pool in new[] { "200", "301", "302" })
        for (int i = 1; i <= 150; i++)
        {
            string rank = i % 45 == 0 ? "5" : i % 8 == 0 ? "4" : "3";
            string item = rank == "5" ? "10000016" : rank == "4" ? "10000031" : "11301";
            rows.Add(new("hk4e", "115832958", 8, new Newtonsoft.Json.Linq.JObject {
                ["id"] = pool + i.ToString("D5"), ["uid"] = "115832958", ["gacha_type"] = pool,
                ["rank_type"] = rank, ["item_id"] = item, ["name"] = "Item " + item,
                ["time"] = new DateTime(2026, 1, 1).AddHours(i).ToString("yyyy-MM-dd HH:mm:ss"),
                ["is_up"] = i % 90 == 0 }));
        }
        archive.Merge(rows);
        var metadata = new GenShin_Launcher_Plus.Service.Library.GachaMetadataService(Path.Combine(root, "metadata.json"));
        var vm = new GachaPlusViewModel(() => new GameBiz("genshin_cn"), archive, metadata, restrictToActiveGame: true);
        var page = new GenShin_Launcher_Plus.Views.GachaPlusPage { DataContext = vm };
        var fixtureWindow = new Window { Width = 1186, Height = 710, Content = page, WindowStartupLocation = WindowStartupLocation.CenterScreen, Title = "Wish dashboard verification" };
        try
        {
            fixtureWindow.Show();
            var timer = Stopwatch.StartNew();
            while ((!vm.HasCards || vm.IsBusy) && timer.Elapsed < TimeSpan.FromSeconds(20)) Pump();
            fixtureWindow.UpdateLayout();
            var avatarImages = Descendants(page).OfType<GenShin_Launcher_Plus.Controls.CachedWishImage>().ToList();
            timer.Restart();
            while (avatarImages.Any(x => !x.LoadingTask.IsCompleted) && timer.Elapsed < TimeSpan.FromSeconds(15)) Pump();
            Check("wish-null-pity-avatar-does-not-convert-image-source", avatarImages.Any(x => x.Url == null && x.Source == null) && bindingLog.Errors.Count == 0);
            Check("wish-character-avatars-load-through-cache-control", avatarImages.Any(x => x.Url != null && x.Source is BitmapSource));
            void Capture(string name)
            {
                Pump(); fixtureWindow.UpdateLayout();
                var b = new RenderTargetBitmap((int)fixtureWindow.ActualWidth, (int)fixtureWindow.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                b.Render(fixtureWindow);
                var composite = new DrawingVisual();
                using (var drawing = composite.RenderOpen())
                {
                    drawing.DrawImage(b, new Rect(0, 0, b.PixelWidth, b.PixelHeight));
                    foreach (string popupName in new[] { "SettingsPopup", "InventoryPopup", "RecordsPopup", "UpdatePopup" })
                    {
                        if (page.FindName(popupName) is not System.Windows.Controls.Primitives.Popup { IsOpen: true, Child: FrameworkElement child }) continue;
                        child.UpdateLayout();
                        var flyout = new RenderTargetBitmap((int)Math.Ceiling(child.ActualWidth), (int)Math.Ceiling(child.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        flyout.Render(child);
                        Point origin = child.PointToScreen(new Point()); Point windowOrigin = fixtureWindow.PointToScreen(new Point());
                        var offset = PresentationSource.FromVisual(fixtureWindow)!.CompositionTarget.TransformFromDevice.Transform(new Point(origin.X - windowOrigin.X, origin.Y - windowOrigin.Y));
                        drawing.DrawImage(flyout, new Rect(offset.X, offset.Y, child.ActualWidth, child.ActualHeight));
                    }
                }
                var rendered = new RenderTargetBitmap(b.PixelWidth, b.PixelHeight, 96, 96, PixelFormats.Pbgra32); rendered.Render(composite);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(rendered));
                using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
            }
            Check("wish-three-pool-cards-have-correct-statistics", vm.Cards.Count == 3 && vm.Cards.All(x => x.Count == 150 && x.HighestHistory.Count == 3 && x.Pity.Pulls == 15));
            Capture("wish-dashboard");
            var menuArrow = (System.Windows.Controls.Primitives.ToggleButton)page.FindName("UpdateAnchor");
            Check("wish-update-arrow-uses-centered-icon-glyph", menuArrow.Content as string == "\uE70D" && menuArrow.Padding.Top == 0);
            var themedScroll = Descendants(page).OfType<ScrollViewer>().First(x => x.Name == "DashboardScroll");
            var scrollGrid = (Grid)themedScroll.Template.LoadContent();
            Check("wish-scrollbar-corner-is-transparent", scrollGrid.Children.OfType<Border>().Any(x => Grid.GetRow(x) == 1 && Grid.GetColumn(x) == 1 && x.Background is SolidColorBrush brush && brush.Color.A == 0));
            var tabs = Descendants(page).OfType<System.Windows.Controls.Primitives.ToggleButton>().Where(x => x.DataContext is WishPoolCard && x.Content as string == "4\u2605").ToList();
            tabs.First().IsChecked = true; Pump();
            Check("wish-rarity-tab-changes-bound-history", !vm.Cards[0].ShowHighest && vm.Cards[0].History.Count > 3);
            tabs.First().IsChecked = false; vm.Cards[0].ShowHighest = true;
            var inventory = Descendants(page).OfType<System.Windows.Controls.Primitives.ToggleButton>().Single(x => x.Name == "InventoryAnchor");
            inventory.IsChecked = true; Pump();
            Check("wish-inventory-toggle-opens-item-summary", vm.IsInventoryOpen && vm.ItemSummary.Sum(x => x.Count) == 450);
            Capture("wish-inventory");
            inventory.IsChecked = false;
            var settings = Descendants(page).OfType<System.Windows.Controls.Primitives.ToggleButton>().Single(x => x.Name == "SettingsAnchor");
            settings.IsChecked = true; Pump();
            var popup = page.FindName("SettingsPopup") as System.Windows.Controls.Primitives.Popup;
            Check("wish-settings-toggle-opens-flyout", vm.IsSettingsOpen && popup?.IsOpen == true);
            const string url = "https://public-operation-hk4e.mihoyo.com/gacha_info/api/getGachaLog?authkey=ui-fixture-only";
            vm.Link = url;
            var copy = Descendants(popup!.Child).OfType<Button>().Single(x => ReferenceEquals(x.Command, vm.CopyUrlCommand));
            var previous = Clipboard.GetDataObject();
            try
            {
                ((IInvokeProvider)new ButtonAutomationPeer(copy).GetPattern(PatternInterface.Invoke)).Invoke();
                timer.Restart();
                do { Pump(); } while ((vm.IsBusy || !Clipboard.ContainsText() || Clipboard.GetText() != url) && timer.Elapsed < TimeSpan.FromSeconds(5));
                Check("wish-copy-url-button-copies-exact-url", Clipboard.ContainsText() && Clipboard.GetText() == url && vm.ErrorText == "");
            }
            finally
            {
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    try { if (previous != null) Clipboard.SetDataObject(previous, true); else Clipboard.Clear(); break; }
                    catch (System.Runtime.InteropServices.COMException) { System.Threading.Thread.Sleep(80); Pump(); }
                }
            }
            Capture("wish-settings");
            vm.Link = ""; vm.IsSettingsOpen = false;
            vm.Cards[0].IsVisible = false; Pump();
            Check("wish-hide-pool-preserves-records", !vm.Cards[0].IsVisible && vm.Records.Count == 450);
            vm.Cards[0].IsVisible = true;
            fixtureWindow.Width = 800; fixtureWindow.Height = 620; Pump(); fixtureWindow.UpdateLayout();
            Check("wish-narrow-window-keeps-card-width-and-scrolling", vm.CardWidth >= 250 && Descendants(page).OfType<ScrollViewer>().Any(x => x.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto));
            Capture("wish-narrow");
        }
        finally
        {
            Check("wish-dashboard-and-flyouts-have-no-binding-conversion-errors", bindingLog.Errors.Count == 0);
            fixtureWindow.Close();
            PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingLog);
        }
    }

    private static void VerifyArchiveAndAuthInteractions(List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 1280, passed, passed ? Array.Empty<string>() : new[] { name }));
        void Layout(FrameworkElement page) { page.Measure(new Size(1280, 800)); page.Arrange(new Rect(0, 0, 1280, 800)); page.UpdateLayout(); Pump(); }
        void Wait(Task task)
        {
            var timer = Stopwatch.StartNew();
            while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(8)) Pump();
            if (!task.IsCompleted) throw new TimeoutException("Archive interaction timed out");
            task.GetAwaiter().GetResult();
        }
        string root = Path.Combine(Environment.CurrentDirectory, "interaction-archive-fixture");
        Directory.CreateDirectory(root);
        var archive = new GenShin_Launcher_Plus.Service.Library.GachaArchiveService(Path.Combine(root, "gacha.json"));
        GenShin_Launcher_Plus.Service.Library.GachaRow Row(string game, string id, string pool) => new(game, "10001", 8,
            new Newtonsoft.Json.Linq.JObject { ["id"] = id, ["uid"] = "10001", ["time"] = "2020-01-01 00:00:00",
                ["gacha_type"] = pool, ["rank_type"] = "4", ["name"] = "交互测试物品" });
        // Identical UID/record IDs across games must never cross the page's scope.
        if (!File.Exists(Path.Combine(root, "gacha.json"))) archive.Merge(new[] { Row("hk4e", "1", "301"),
            Row("hkrpg", "1", "11"), Row("hkrpg", "2", "12"), Row("nap", "1", "2") });
        var metadata = new GenShin_Launcher_Plus.Service.Library.GachaMetadataService(Path.Combine(root, "metadata.json"));
        var libraryVm = new LibraryPageViewModel(new GameBiz("starrail_cn"), "星铁", "", archive,
            new GenShin_Launcher_Plus.Service.Library.PlayTimeService(Path.Combine(root, "time")), metadata);
        var library = new GenShin_Launcher_Plus.Views.LibraryPage { DataContext = libraryVm };
        Wait(libraryVm.LoadAsync()); Layout(library);
        var pool = Descendants(library).OfType<ComboBox>().Single();
        Check("archive-ui-pools-and-records-only-contain-selected-game", libraryVm.Records.Count == 2 &&
            libraryVm.Records.All(x => x.Game == "hkrpg") && pool.Items.Count == 3);
        pool.SelectedIndex = 1; Pump();
        Check("archive-ui-pool-selection-filters-records-and-statistics", libraryVm.Records.Count == 1 && libraryVm.Statistics.Count == 1 &&
            libraryVm.Records[0].PoolName == "角色活动跃迁");
        pool.SelectedIndex = 0; Pump();
        Check("archive-ui-all-pools-restores-only-current-game", libraryVm.Records.Count == 2 && libraryVm.Records.All(x => x.Game == "hkrpg"));
        var gachaVm = new GachaPlusViewModel(() => new GameBiz("starrail_cn"), archive, metadata);
        var gacha = new GenShin_Launcher_Plus.Views.GachaPlusPage { DataContext = gachaVm };
        Wait(gachaVm.LoadAsync()); Layout(gacha);
        var account = Descendants(gacha).OfType<ComboBox>().Single(x => ReferenceEquals(x.ItemsSource, gachaVm.Accounts));
        account.SelectedItem = gachaVm.Accounts.Single(x => x.Game == "hk4e"); Pump();
        Check("gacha-ui-account-selection-changes-game-records", gachaVm.Records.Count == 1 && gachaVm.Records[0].Game == "hk4e");
        var range = Descendants(gacha).OfType<ComboBox>().Single(x => ReferenceEquals(x.ItemsSource, gachaVm.Ranges));
        range.SelectedIndex = 2; Pump();
        Check("gacha-ui-empty-range-clears-record-and-revision-state", gachaVm.Records.Count == 0 && !gachaVm.CanRevise &&
            gachaVm.SelectedRecord == null && gachaVm.RevisionTime == "" && gachaVm.RevisionPool == "");
        range.SelectedIndex = 0; Pump();
        Check("gacha-ui-range-reset-restores-selected-account", gachaVm.Records.Count == 1 && gachaVm.SelectedRecord != null);
        var auth = new GenShin_Launcher_Plus.Views.AuthPage(); Layout(auth);
        var authVm = (AuthPageViewModel)auth.DataContext;
        var save = Descendants(auth).OfType<Button>().Single(x => x.Content as string == "保存并验证");
        ((IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
        Check("auth-ui-empty-submit-has-readable-error", authVm.ErrorText.Contains("至少填写", StringComparison.Ordinal) && !authVm.IsBusy);
        typeof(AuthPageViewModel).GetProperty(nameof(AuthPageViewModel.IsBusy))!.SetValue(authVm, true); Pump();
        Check("auth-ui-busy-locks-region-and-duplicate-submit", !save.IsEnabled && Descendants(auth).OfType<ComboBox>().All(x => !x.IsEnabled));
        typeof(AuthPageViewModel).GetProperty(nameof(AuthPageViewModel.IsBusy))!.SetValue(authVm, false); Pump();
        Check("auth-ui-completion-restores-editing", save.IsEnabled && Descendants(auth).OfType<ComboBox>().All(x => x.IsEnabled));
    }
    private static void VerifyCommunityImport(GenShin_Launcher_Plus.MainWindow owner, string output, List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 540, passed, passed ? Array.Empty<string>() : new[] { name }));
        void Wait(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(5)) Pump();
            if (!condition()) throw new TimeoutException("Community import interaction timed out");
        }
        void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        void Snapshot(GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow dialog, string name)
        {
            dialog.UpdateLayout();
            var image = new RenderTargetBitmap(540, 570, 96, 96, PixelFormats.Pbgra32); image.Render((Visual)dialog.Content);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
        }
        string root = Path.Combine(output, "community-import-fixture");
        using var handler = new AuthTests.CommunityImportHandler();
        using var client = new System.Net.Http.HttpClient(handler);
        var auth = new GenShin_Launcher_Plus.Service.Community.CommunityAuthService(client, root);
        var records = new GenShin_Launcher_Plus.Service.Community.CommunityRecordService(auth, Path.Combine(root, "cache"));
        var vm = new CommunityRecordsViewModel("daily", "genshin", auth, records);
        var page = new GenShin_Launcher_Plus.Views.CommunityRecordsPage("daily") { DataContext = vm };
        var host = new Window { Content = page, Width = 980, Height = 620, Owner = owner, ShowInTaskbar = false };
        host.Show(); Pump();
        var import = (Button)page.FindName("ImportCredentialsButton");
        Check("community-page-exposes-import-command", import.IsVisible && ReferenceEquals(import.Command, vm.ImportCredentialsCommand));
        GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow? opened = null;
        Exception? callbackError = null;
        // Drive the real modal command with the dispatcher, just as a user would.
        void Drive(Action<GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow> action)
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                opened = Application.Current.Windows.OfType<GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow>().Single();
                try { action(opened); }
                catch (Exception ex) { callbackError = ex; opened.Close(); }
            }));
        }
        Drive(dialog =>
        {
            ((PasswordBox)dialog.FindName("CookieInput")).Password = "ltuid=9009; ltoken=fixture-cookie";
            Snapshot(dialog, "community-import-cookie");
            Click((Button)dialog.FindName("ImportButton"));
        });
        Click(import); Pump();
        Wait(() => vm.HasRoles && !vm.IsBusy);
        Check("community-import-selects-verified-account-and-refreshes-roles", callbackError == null && vm.SelectedAccount?.Id == "China:9009" && vm.SelectedRole?.Uid == "100000001");
        Check("community-success-clears-password-fields", opened?.Account != null && ((PasswordBox)opened.FindName("CookieInput")).Password.Length == 0);
        var selected = vm.SelectedAccount;
        Drive(dialog =>
        {
            ((PasswordBox)dialog.FindName("CookieInput")).Password = "transient-cookie";
            ((ComboBox)dialog.FindName("CredentialTypeSelector")).SelectedIndex = 1;
            Check("community-mode-switch-clears-hidden-cookie", ((PasswordBox)dialog.FindName("CookieInput")).Password.Length == 0);
            var stoken = (PasswordBox)dialog.FindName("StokenInput"); stoken.Password = "v2_fixture-secret";
            Snapshot(dialog, "community-import-stoken");
            Click((Button)dialog.FindName("ImportButton")); Pump();
            Check("community-missing-mid-keeps-dialog-open-with-error", dialog.IsVisible && ((TextBlock)dialog.FindName("MessageText")).Text.Contains("MID") && stoken.Password.Length == 0);
            dialog.Close();
        });
        Click(import); Pump();
        Check("community-cancelled-import-preserves-selected-account", vm.SelectedAccount?.Id == selected?.Id && callbackError == null);
        handler.FailExchange = true;
        Drive(dialog =>
        {
            ((ComboBox)dialog.FindName("CredentialTypeSelector")).SelectedIndex = 1;
            ((PasswordBox)dialog.FindName("StokenInput")).Password = "v2_fixture-secret";
            ((PasswordBox)dialog.FindName("MidInput")).Password = "fixture-mid";
            Click((Button)dialog.FindName("ImportButton")); Pump();
            string message = ((TextBlock)dialog.FindName("MessageText")).Text;
            Check("community-import-api-error-does-not-display-secret", message.Contains("失效") && !message.Contains("fixture-secret") && dialog.IsVisible);
            dialog.Close();
        });
        Click(import); Pump();
        handler.FailExchange = false;
        // Closing while a network request is pending must cancel it before saving.
        using var delayedHandler = new AuthTests.CommunityImportHandler { DelayProfile = true };
        using var delayedClient = new System.Net.Http.HttpClient(delayedHandler);
        var delayedAuth = new GenShin_Launcher_Plus.Service.Community.CommunityAuthService(delayedClient, Path.Combine(root, "cancelled"));
        var cancelledDialog = new GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow(delayedAuth, GenShin_Launcher_Plus.Service.Community.CommunityRegion.China) { Owner = owner };
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
        {
            ((PasswordBox)cancelledDialog.FindName("CookieInput")).Password = "ltuid=9009; ltoken=fixture-cookie";
            Click((Button)cancelledDialog.FindName("ImportButton")); Pump();
            Check("community-pending-import-blocks-duplicate-submit", !((Button)cancelledDialog.FindName("ImportButton")).IsEnabled && !((StackPanel)cancelledDialog.FindName("InputPanel")).IsEnabled);
            cancelledDialog.Close();
        }));
        cancelledDialog.ShowDialog(); Wait(() => delayedHandler.ProfileCancelled);
        Check("community-close-cancels-request-and-does-not-save-account", delayedAuth.GetAccounts().Count == 0 && ((PasswordBox)cancelledDialog.FindName("CookieInput")).Password.Length == 0);
        var global = new GenShin_Launcher_Plus.Views.CommunityCredentialImportWindow(auth, GenShin_Launcher_Plus.Service.Community.CommunityRegion.Global);
        Check("community-global-dialog-disables-unsupported-stoken-mode", !((ComboBoxItem)((ComboBox)global.FindName("CredentialTypeSelector")).Items[1]).IsEnabled);
        global.Close(); host.Close();
    }

    private static void VerifyGameSettingsDialog(List<Result> results)
    {
        void Check(string name, bool passed) => results.Add(new(name, 800, passed, passed ? Array.Empty<string>() : new[] { name }));
        GenShin_Launcher_Plus.App.Current.DataModel.Width = "1";
        GenShin_Launcher_Plus.App.Current.DataModel.Height = "";
        var dialog = new GenShin_Launcher_Plus.Views.GameSettingsWindow();
        var vm = (SettingsPageViewModel)dialog.DataContext;
        Check("fresh-or-invalid-display-settings-have-usable-defaults", vm.Width == "1600" && vm.Height == "900");
        var panel = (GenShin_Launcher_Plus.Views.GameSettingsPanel)dialog.Content;
        vm.SelectDialogStartupCommand.Execute(null);
        panel.Measure(new Size(800, 480)); panel.Arrange(new Rect(0, 0, 800, 480)); panel.UpdateLayout(); Pump();
        var mode = (ComboBox)panel.FindName("WindowModeSelector");
        var width = (TextBox)panel.FindName("ResolutionWidthInput");
        var height = (TextBox)panel.FindName("ResolutionHeightInput");
        var borderless = (CheckBox)panel.FindName("BorderlessToggle");
        Check("game-settings-window-controls-are-visible-and-enabled", mode.IsEnabled && width.IsEnabled &&
            mode.Visibility == Visibility.Visible && vm.DialogTabIndex == 1 && mode.Items.Count == 2);
        mode.SelectedIndex = 1; width.Text = "1920"; height.Text = "1080"; borderless.IsChecked = true; Pump();
        var inputHost = (ScrollViewer)width.Template.FindName("PART_ContentHost", width);
        Check("resolution-text-host-is-centered-and-not-clipped", inputHost.VerticalAlignment == VerticalAlignment.Center && inputHost.ActualHeight >= width.FontSize);
        var data = GenShin_Launcher_Plus.App.Current.DataModel;
        Check("game-settings-controls-update-launch-settings", data.FullSize == 1 && data.Width == "1920" && data.Height == "1080" && data.IsPopup);
        vm.DisplaySizeLists = new List<DisplaySizeListModel> { new() { SizeName = "1280 x 720", Width = "1280", Height = "720" } };
        ((ComboBox)panel.FindName("ResolutionPresetSelector")).SelectedIndex = 0; Pump();
        Check("game-settings-preset-updates-resolution-inputs", width.Text == "1280" && height.Text == "720" && data.Width == "1280" && data.Height == "720");
        mode.SelectedIndex = 0; Pump();
        Check("game-settings-windowed-mode-can-be-restored", data.FullSize == 0);
        var saveButton = (Button)panel.FindName("SaveStartupSettingsButton");
        void ClickSave() { ((IInvokeProvider)new ButtonAutomationPeer(saveButton).GetPattern(PatternInterface.Invoke)).Invoke(); Pump(); }
        Check("startup-save-button-uses-launcher-settings-command", saveButton.Command == vm.SaveStartupSettingsCommand);
        width.Text = "0"; height.Text = "0"; Pump();
        ClickSave();
        Check("invalid-resolution-save-preserves-last-valid-config", data.Width == "1280" && data.Height == "720" &&
            vm.StartupSettingsStatus.Contains("有效分辨率", StringComparison.Ordinal));
        vm.SaveDisplaySizeCommand.Execute(null);
        Check("zero-resolution-preset-rejected-without-exception", vm.DisplaySizeLists?.Count == 1 &&
            vm.StartupSettingsStatus.Contains("有效分辨率", StringComparison.Ordinal));
        width.Text = "oops"; height.Text = "99999"; Pump();
        Check("invalid-resolution-input-does-not-corrupt-config", data.Width == "1280" && data.Height == "720");
        width.Text = "1600"; height.Text = "900"; Pump();
        Check("manual-resolution-edit-clears-stale-preset-selection", ((ComboBox)panel.FindName("ResolutionPresetSelector")).SelectedIndex == -1);
        width.Text = "1280"; height.Text = "720"; Pump();
        Check("matching-resolution-selects-existing-preset", ((ComboBox)panel.FindName("ResolutionPresetSelector")).SelectedIndex == 0);
        vm.UseThirdPartyTool = true; vm.ThirdPartyToolPath = "missing-tool.exe";
        ClickSave();
        Check("startup-save-explains-missing-third-party-tool", vm.StartupSettingsStatus.Contains("有效的第三方", StringComparison.Ordinal));
        vm.UseThirdPartyTool = false;
        ClickSave();
        Check("startup-save-shows-inline-success", ((TextBlock)panel.FindName("StartupSettingsFeedback")).Text.Contains("已保存", StringComparison.Ordinal));
        var snapshot = new RenderTargetBitmap(800, 480, 96, 96, PixelFormats.Pbgra32);
        snapshot.Render(panel);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(snapshot));
        using (var screenshot = File.Create(Path.Combine(Environment.CurrentDirectory, "game-settings-interaction.png"))) encoder.Save(screenshot);
        string fakeInstall = Path.Combine(Environment.CurrentDirectory, "settings-launch-fixture");
        Directory.CreateDirectory(fakeInstall);
        File.WriteAllText(Path.Combine(fakeInstall, GameProfiles.Genshin.GetExeName(new GameBiz("genshin_cn"))), "");
        var request = new GameLaunchService(new GenShin_Launcher_Plus.Core.LauncherSession(data)).BuildRequest(
            new GameBiz("genshin_cn"), fakeInstall, null, out var error);
        Check("game-settings-reach-actual-launch-request", error == null && request != null &&
            request.Arguments.Contains("-screen-width 1280") && request.Arguments.Contains("-screen-height 720") &&
            request.Arguments.Contains("-screen-fullscreen 0") && request.Arguments.Contains("-popupwindow"));
        var registryProbe = new RegistryRestoreProbe();
        typeof(SettingsPageViewModel).GetField("_registryService", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(vm, registryProbe);
        string oldPath = data.GamePath;
        string oldAccount = data.SwitchUser;
        vm.GamePath = fakeInstall; vm.SwitchUser = "interaction-saved-account";
        vm.SaveSettingsCommand.Execute(null); Pump();
        Check("saving-install-or-display-settings-does-not-restore-account", registryProbe.Restores == 0);
        data.GamePath = oldPath; data.SwitchUser = oldAccount;
        dialog.Close();
        var reopened = new GenShin_Launcher_Plus.Views.GameSettingsWindow();
        var reopenedVm = (SettingsPageViewModel)reopened.DataContext;
        Check("game-settings-survive-dialog-reopening", reopenedVm.FullSize == 0 && reopenedVm.Width == "1280" && reopenedVm.Height == "720" && reopenedVm.IsPopup);
        using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Settings Escape regression") { Width = 1, Height = 1, WindowStyle = 0 }))
        {
            bool closed = false; reopened.Closed += (_, _) => closed = true;
            var escape = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Escape)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            reopened.RaiseEvent(escape); Pump();
            Check("settings-dialog-escape-closes-without-main-navigation", closed && escape.Handled);
        }
        var persisted = new GenShin_Launcher_Plus.Core.DataModel(Path.Combine(Environment.CurrentDirectory, "Config", "Setting.ini"));
        Check("game-settings-survive-config-reload", persisted.FullSize == 0 && persisted.Width == "1280" && persisted.Height == "720" && persisted.IsPopup);
    }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static void VerifyStateAndAccounts(GenShin_Launcher_Plus.MainWindow window, List<Result> results)
    {
        var vm = window.ViewModel;
        void Check(string name, bool passed) => results.Add(new(name, 1280, passed, passed ? Array.Empty<string>() : new[] { name }));
        void Until(Func<bool> condition)
        {
            var timeout = Stopwatch.StartNew();
            while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(8)) Pump();
            if (!condition()) throw new TimeoutException("Controlled UI operation did not finish");
        }
        var started = new TaskCompletionSource();
        var oldResult = new TaskCompletionSource<GameStateInfo>();
        var old = vm.RefreshGameStateAsync((biz, path, ct) => { started.TrySetResult(); return oldResult.Task; });
        Until(() => started.Task.IsCompleted);
        Check("local-state-visible-before-network", vm.CurrentGameState != null &&
            vm.VersionStatusText != "正在检查游戏状态…" && vm.CanChangeGameSelection);
        var latest = vm.RefreshGameStateAsync((biz, path, ct) => Task.FromResult(
            new GameStateInfo { GameBiz = biz, InstallPath = path ?? "", State = GameState.NotInstalled }));
        Until(() => latest.IsCompleted); latest.GetAwaiter().GetResult();
        oldResult.SetException(new InvalidOperationException("stale failure"));
        Until(() => old.IsCompleted); old.GetAwaiter().GetResult();
        Check("stale-failure-does-not-overwrite-new-state", vm.GameStateErrorText == "" && !vm.IsGameStateLoading && vm.ShowInstallPanel);
        var failure = vm.RefreshGameStateAsync((biz, path, ct) => Task.FromException<GameStateInfo>(new IOException("offline")));
        var localState = vm.CurrentGameState;
        Until(() => failure.IsCompleted); failure.GetAwaiter().GetResult();
        Check("offline-preserves-local-install-state", localState != null && ReferenceEquals(localState, vm.CurrentGameState));
        var recovered = vm.RefreshGameStateAsync((biz, path, ct) => Task.FromResult(
            new GameStateInfo { GameBiz = biz, InstallPath = path ?? "", State = GameState.NotInstalled }));
        Until(() => recovered.IsCompleted); recovered.GetAwaiter().GetResult();
        Check("successful-retry-clears-error", vm.GameStateErrorText == "");
        string activeBiz = GenShin_Launcher_Plus.App.Current.DataModel.ActiveGameBiz;
        if (!window.IsVisible) { window.Show(); Pump(); }
        var current = new UserListModel { UserName = "", GameBiz = activeBiz, Uid = "123456", DisplayName = "本地登录" };
        var saved = new List<UserListModel> { new() { UserName = "saved", DisplayName = "已保存", GameBiz = activeBiz, Uid = "123456" },
            new() { UserName = "other", GameBiz = "starrail_global", Uid = "123456" } };
        vm.RefreshAccountOptions(current, saved);
        Check("current-login-matches-saved-account-by-uid", vm.AccountOptions.Count == 1 && vm.SelectedAccountIndex == 0 && vm.ActiveAccountDisplay == "已保存");
        current.Uid = "654321";
        vm.RefreshAccountOptions(current, saved);
        Check("unsaved-login-appears-in-account-selector", vm.AccountOptions.Count == 2 && vm.SelectedAccountIndex == 0 && vm.ActiveAccountDisplay == "本地登录");
        Pump();
        var homeSelector = Descendants((DependencyObject)window.Content).OfType<ComboBox>().Single(x => x.Name == "HomeAccountSelector");
        Check("home-control-defaults-to-current-local-login", homeSelector.SelectedIndex == 0 && homeSelector.SelectedItem is UserListModel { IsCurrent: true });
        vm.SelectedAccountIndex = 1;
        vm.RefreshAccountOptions(current, saved, preserveSelection: true); Pump();
        Check("window-focus-refresh-preserves-manual-account-choice", homeSelector.SelectedIndex == 1 && vm.CanApplySelectedAccount);
        vm.RefreshAccountOptions(current, saved); Pump();
        var probe = new RegistryRestoreProbe();
        var registryField = typeof(MainWindowViewModel).GetField("_registryService", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var originalRegistry = registryField.GetValue(vm);
        registryField.SetValue(vm, probe);
        vm.SelectedAccountIndex = 1;
        Check("choosing-saved-account-does-not-restore-until-confirmed", probe.Restores == 0 && vm.CanApplySelectedAccount && vm.ActiveAccountDisplay == "本地登录");
        vm.ApplySelectedGameAccountCommand.Execute(null);
        Check("confirm-account-switch-performs-explicit-restore", probe.Restores == 1);
        registryField.SetValue(vm, originalRegistry);
        vm.RefreshAccountOptions(current, saved);
        vm.SelectedAccountIndex = 0;
        Check("selecting-current-unsaved-login-does-not-restore-file", vm.SelectedAccountIndex == 0);
        vm.RefreshAccountOptions(null, saved);
        Check("missing-login-does-not-mark-stale-saved-account-current", vm.SelectedAccountIndex == -1);
        var pending = new TaskCompletionSource<GameStateInfo>();
        var pendingRefresh = vm.RefreshGameStateAsync((biz, path, ct) => pending.Task);
        var image = (Image)window.FindName("BackgroundImage");
        image.Source = new DrawingImage();
        vm.SelectedGameIndex = GameProfiles.All.FindIndex(x => x.Id == "starrail");
        Check("game-switch-does-not-wait-for-metadata", vm.CurrentGameDisplayName.Contains("星穹", StringComparison.Ordinal) &&
            vm.CurrentGameState?.GameBiz.StartsWith("starrail", StringComparison.Ordinal) == true);
        // Cached artwork may finish immediately; either it or the default must replace the old image.
        Check("game-switch-displays-wallpaper-immediately", image.Source is BitmapSource);
        pending.TrySetResult(new GameStateInfo { GameBiz = activeBiz, State = GameState.Ready });
        Until(() => pendingRefresh.IsCompleted);
        pendingRefresh.GetAwaiter().GetResult();
        Check("stale-success-does-not-overwrite-selected-game", vm.CurrentGameState?.GameBiz.StartsWith("starrail", StringComparison.Ordinal) == true);
        vm.SelectedGameIndex = GameProfiles.All.FindIndex(x => x.Id == "genshin");
    }
    private static void VerifyDownloadInteraction(GenShin_Launcher_Plus.MainWindow window, string output, List<Result> results)
    {
        var vm = window.ViewModel;
        var data = GenShin_Launcher_Plus.App.Current.DataModel;
        string originalBiz = data.ActiveGameBiz;
        string originalPath = data.GetExactGamePath("starrail_cn");
        void Check(string name, bool passed) => results.Add(new(name, 1280, passed, passed ? Array.Empty<string>() : new[] { name }));
        string fixture = Path.Combine(output, "download-switch-fixture");
        Directory.CreateDirectory(fixture);
        File.WriteAllText(Path.Combine(fixture, GameProfiles.FindById("starrail")!.GetExeName(new GameBiz("starrail_cn"))), "");
        File.WriteAllText(Path.Combine(fixture, "config.ini"), "[General]\ngame_version=4.6.0\n");
        data.SetGamePath("starrail_cn", fixture);
        vm.SelectedGameIndex = GameProfiles.All.FindIndex(x => x.Id == "genshin");
        typeof(GameInstallService).GetMethod("BeginOperation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(vm.InstallService, new object[] { GameInstallOperation.Install, data.ActiveGameBiz, Path.Combine(output, "fake-download") });
        string taskBiz = vm.InstallService.ActiveGameBiz;
        try
        {
            vm.InstallService.State = GameInstallState.Downloading;
            vm.SelectedGameIndex = GameProfiles.All.FindIndex(x => x.Id == "starrail");
            Check("downloading-does-not-lock-game-selection", data.ActiveBiz.Game == "starrail" && vm.InstallService.ActiveGameBiz == taskBiz);
            var refresh = vm.RefreshGameStateAsync((biz, path, ct) => Task.FromResult(new GameStateInfo { GameBiz = biz, InstallPath = path ?? "", State = GameState.Ready }));
            while (!refresh.IsCompleted) Pump();
            refresh.GetAwaiter().GetResult();
            Check("other-installed-game-shows-launch-action-during-download", vm.ActionButtonEnabled && vm.ActionButtonText == vm.languages.RunGameBtn && !vm.IsCurrentGameTask);
            vm.InstallService.State = GameInstallState.Error;
            vm.InstallService.ErrorText = "insufficient disk space";
            Check("disk-space-error-keeps-cancel-action-enabled", vm.CanStopInstall);
            var details = Descendants((DependencyObject)window.Content).OfType<Button>().Single(x => System.Windows.Automation.AutomationProperties.GetName(x) == "查看下载任务详情");
            details.Command.Execute(details.CommandParameter);
            Check("task-details-opens-task-page-instead-of-game-settings", vm.CurrentPage is GenShin_Launcher_Plus.Views.BackgroundTasksPage);
            Pump();
            var taskPage = (GenShin_Launcher_Plus.Views.BackgroundTasksPage)vm.CurrentPage!;
            var taskVm = (BackgroundTasksViewModel)taskPage.DataContext;
            Check("task-page-removes-description-and-scope-paragraphs", !Descendants(taskPage).OfType<TextBlock>().Any(x => x.Text == taskVm.Description || x.Text == taskVm.ScopeText));
            var taskTitle = Descendants(taskPage).OfType<TextBlock>().Single(x => x.Text == taskVm.Title);
            var titleHeader = Descendants(taskPage).OfType<Border>().First(x => x.Style == taskPage.FindResource("SubPageHeader"));
            Check("task-page-header-keeps-complete-title-visible", taskTitle.TranslatePoint(new Point(), titleHeader).Y >= 0 && taskTitle.TranslatePoint(new Point(0, taskTitle.ActualHeight), titleHeader).Y <= titleHeader.ActualHeight);
            vm.InstallService.Stop();
            Check("cancel-failed-task-dismisses-global-task-bar", !vm.ShowProgressPanel && vm.InstallService.State == GameInstallState.Stopped);
        }
        finally
        {
            vm.InstallService.State = GameInstallState.Idle;
            data.SetGamePath("starrail_cn", originalPath);
            data.ActiveGameBiz = originalBiz;
            vm.RefreshGameSelector();
            vm.NavigateHomeCommand.Execute(null);
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
