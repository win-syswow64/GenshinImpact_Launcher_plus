using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;

internal static class WorkspacePreview
{
    public static void Render(string root)
    {
        string output = Path.Combine(root, "artifacts", "ui-redesign");
        Directory.CreateDirectory(output);
        foreach (var (width, height, expanded) in new[] { (980, 620, true), (1280, 800, true), (980, 620, false) })
        foreach (string area in new[] { "home", "records", "tools" })
        {
            FrameworkElement page = ReadPage(root, area == "home" ? "HomePage" : "FeatureHubPage");
            if (area != "home") page.DataContext = new FeatureHubViewModel(new GameBiz("genshin_cn"), "原神", area == "records" ? "records" : "all", _ => { });
            var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "MainWindow.xaml"));
            document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
            document.Root.Attribute("Icon")?.Remove();
            foreach (var attribute in document.Descendants().Attributes("SelectedIndex").ToList())
                attribute.Value = attribute.Value.Replace("}", ", Mode=OneWay}");
            foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName is "MouseLeftButtonDown" or "MediaOpened" or "MediaFailed" or "MediaEnded").ToList()) attribute.Remove();
            foreach (var attribute in document.Descendants().Attributes("Source").Where(x => x.Value.StartsWith('/')).ToList())
                attribute.Value = "pack://application:,,,/GenShin_Launcher_Plus;component" + attribute.Value;
            var window = (Window)XamlReader.Parse(document.ToString());
            window.Width = width; window.Height = height;
            window.DataContext = new
            {
                Title = "GenShin Launcher Plus", CurrentSection = area, CurrentPage = page,
                IsSidebarExpanded = expanded, SidebarWidth = expanded ? 200 : 70, SidebarButtonWidth = expanded ? 184 : 54,
                CurrentGameDisplayName = "原神", CurrentServerDisplay = "国服 · 官方", VersionStatusText = "当前版本 6.0 · 已是最新",
                ActiveAccountDisplay = "旅行者", ActionButtonText = "开始游戏", ActionButtonEnabled = true,
                CanVerifyGame = true, CanRepairGame = true, ShowProgressPanel = true, ShowPreDownloadButton = true,
                InstallStatusTitle = "正在预下载", InstallDetailText = "2.1 GB / 8.4 GB · 12 MB/s · 复用 128 个文件",
                InstallControlText = "暂停", CanToggleInstallPause = true,
                InstallService = new { ProgressText = "25%", ProgressPercent = 25.0, HasReusedResources = true, ReuseSummary = "已复用 128 个文件，减少下载 1.6 GB" },
                DisplayedGameNews = new[] { new { Title = "版本更新公告与活动说明", Date = "09-19" }, new { Title = "新版本活动现已开启", Date = "09-18" } },
                IsAnnouncementNewsSelected = true, CanChangeGameSelection = true,
                ServerDisplayNames = new[] { "国服", "国际服", "B 服" }, SelectedServerIndex = 0, SelectedGameIndex = 0,
                GameList = new[] { "genshin", "starrail", "zzz", "honkai3" }.Select(x => new { DisplayName = x, IsInstalled = true, IconPath = $"pack://application:,,,/GenShin_Launcher_Plus;component/Images/{x}_icon.png" }).ToList(),
                NavScreenshotsVisible = Visibility.Visible, NavQQGroupVisible = Visibility.Visible, NavAboutVisible = Visibility.Visible,
                OverlayVisible = area == "home" ? Visibility.Collapsed : Visibility.Visible
            };
            var visual = (FrameworkElement)window.Content;
            visual.Measure(new Size(width, height)); visual.Arrange(new Rect(0, 0, width, height)); visual.UpdateLayout();
            VerifyProgress(visual);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, $"{area}-{width}-{(expanded ? "expanded" : "compact")}.png"));
            encoder.Save(file);
            window.Content = null; window.Close();
        }
    }

    private static FrameworkElement ReadPage(string root, string name)
    {
        var doc = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", name + ".xaml"));
        doc.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        return (FrameworkElement)XamlReader.Parse(doc.ToString());
    }

    private static void VerifyProgress(DependencyObject element)
    {
        if (element is ProgressBar bar && bar.Value == 25)
        {
            var track = (FrameworkElement?)bar.Template.FindName("PART_Track", bar);
            var indicator = (FrameworkElement?)bar.Template.FindName("PART_Indicator", bar);
            if (track == null || indicator == null || track.ActualWidth <= 0 || Math.Abs(indicator.ActualWidth - track.ActualWidth * .25) > 1)
                throw new InvalidOperationException("Progress indicator must render the actual 25% task progress.");
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) VerifyProgress(VisualTreeHelper.GetChild(element, i));
    }
}
