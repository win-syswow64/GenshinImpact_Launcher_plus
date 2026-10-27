using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using GenShin_Launcher_Plus.Converters;

// Render source XAML with fixture data, without starting the launcher, touching
// user configuration, querying APIs or launching a game.
internal static class UiPreview
{
    /// <summary>
    /// Creates the application resources the shipped XAML resolves against: the
    /// design system dictionary plus the converters used by bindings. The preview
    /// harness and the layout dump both build the shell this way so they render the
    /// same tree as the launcher.
    /// </summary>
    internal static Application CreateApplication()
    {
        var app = new Application
        {
            // Closing one rendered window must not tear the application (and with it
            // the merged design system) down before the remaining previews run.
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/GenShin_Launcher_Plus;component/Themes/HoyoPlayTheme.xaml"),
        });
        app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
        app.Resources["IndexEquals"] = new IndexEqualsConverter();
        return app;
    }

    public static int Run(string root)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = CreateApplication();
                var output = Path.Combine(root, "artifacts", "review-20260912", "ui");
                Directory.CreateDirectory(output);
                foreach (var width in new[] { 700, 910, 1210 })
                {
                    var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "HomePage.xaml"));
                    document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
                    var page = (FrameworkElement)XamlReader.Parse(document.ToString());
                    var window = new Window
                    {
                        Content = page,
                        DataContext = new
                        {
                            CurrentGameDisplayName = "原神",
                            CurrentServerDisplay = "国服 · 官方",
                            VersionStatusText = "当前版本 6.0 · 已是最新",
                            ActiveAccountDisplay = "旅行者",
                            ActionButtonText = "开始游戏",
                            ActionButtonEnabled = true,
                            CanVerifyGame = true, CanRepairGame = true,
                            ShowProgressPanel = true, ShowPreDownloadButton = true,
                            InstallStatusTitle = "正在预下载", InstallDetailText = "2.1 GB / 8.4 GB · 12 MB/s",
                            InstallControlText = "暂停", CanToggleInstallPause = true,
                            InstallService = new { ProgressText = "25%", ProgressPercent = 25.0 },
                            ShowGameNews = true,
                            DisplayedGameNews = new[] { new { Title = "版本更新公告与活动说明", Date = "09-12" } },
                            IsAnnouncementNewsSelected = true,
                        },
                    };
                    page.Measure(new Size(width, 520));
                    page.Arrange(new Rect(0, 0, width, 520));
                    page.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(width, 520, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(page);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, $"home-{width}.png"));
                    encoder.Save(file);
                    window.Content = null;
                    window.Close();
                }
                foreach (var width in new[] { 700, 1100 })
                {
                    var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "LibraryPage.xaml"));
                    document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
                    var page = (FrameworkElement)XamlReader.Parse(document.ToString());
                    page.DataContext = new
                    {
                        ContextLabel = "原神 · genshin_cn", IsIdle = true, IsBusy = false, SupportsCloud = true,
                        Status = "同步完成，新增 20 条记录。", TimeSummary = "总计 125.4 小时    今日 32 分钟    近 7 天 3.5 小时",
                        Records = new[] { new { Game = "hk4e", Uid = "100000001", Type = "301", Name = "测试角色", Rank = "5", Time = "2026-09-19 12:30:00" } },
                        Sessions = new[] { new { Started = DateTimeOffset.Now.AddHours(-1), LastSeen = DateTimeOffset.Now, Minutes = 60, Completed = true } }
                    };
                    page.Measure(new Size(width, 520));
                    page.Arrange(new Rect(0, 0, width, 520));
                    page.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(width, 520, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(page);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, $"library-{width}.png"));
                    encoder.Save(file);
                }
                WorkspacePreview.Render(root);
                app.Shutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) { Console.Error.WriteLine(error); return 1; }
        Console.WriteLine("UI previews rendered.");
        return 0;
    }
}
