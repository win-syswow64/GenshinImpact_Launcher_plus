using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.Service.Runtime.Gamepad;
using GenShin_Launcher_Plus.Service.Screenshot;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json.Linq;

internal static class WorkspacePreview
{
    public static void Render(string root)
    {
        string output = Path.Combine(root, "artifacts", "ui-redesign");
        Directory.CreateDirectory(output);
        foreach (var (width, height) in new[] { (980, 620), (1280, 800) })
        foreach (string area in ShellFixture.Areas)
        {

            // The shell must bind cleanly against the view model surface it declares.
            var failures = ShellFixture.Render(root, area, width, height, visual =>
            {
                VerifyProgress(visual);
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"{area}-{width}.png"));
                encoder.Save(file);
            });
            if (failures.Count > 0)
                throw new InvalidOperationException(
                    $"Rendering {area} at {width}x{height} produced failed bindings:{Environment.NewLine}{ShellFixture.Describe(failures)}");

        }
        RenderCommunity(root, output);
        RenderScreenshotTools(root, output);
        RenderScreenshots(root, output);
        RenderRuntimeTools(root, output);
        RenderShellTools(root, output);
        RenderBackgroundGallery(root, output);
        RenderReservation(root, output);
        RenderAuth(root, output);
        RenderNotices(root, output);
        RenderGachaPlus(root, output);
        RenderBeyond(root, output);
        RenderTimePlus(root, output);
        RenderGraphics(root, output);
        RenderBackgroundTasks(root, output);
    }

    private static void RenderReservation(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "ReservationPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = new ReservationPageViewModel(
            new ReservationService(Path.Combine(Path.GetTempPath(), "glp-preview-reservation.json")),
            () => new GameBiz("genshin_cn"));
        RenderElement(page, 1100, 760, Path.Combine(output, "reservation-1100.png"));
    }

    private static void RenderAuth(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "AuthPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName is "KeyDown" or "Click").ToList())
            attribute.Remove();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-auth-preview");
        Directory.CreateDirectory(fixtureRoot);
        var vm = new AuthPageViewModel(
            new GenShin_Launcher_Plus.Service.Community.CommunityAuthService(
                root: Path.Combine(fixtureRoot, "community")),
            new GenShin_Launcher_Plus.Service.Community.GameAuthCredentialStore(
                Path.Combine(fixtureRoot, "game-auth.json")),
            new GenShin_Launcher_Plus.Service.Community.GameAuthTicketService(),
            () => new GameBiz("genshin_cn"));
        page.DataContext = vm;
        RenderElement(page, 1100, 900, Path.Combine(output, "auth-1100.png"));
    }

    private static void RenderNotices(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "NoticesPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(x => x.Name.LocalName is "KeyDown" or "SelectionChanged").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-notices-preview");
        Directory.CreateDirectory(fixtureRoot);
        var fixture = new List<GenShin_Launcher_Plus.Models.HoYoPlay.GameNewsItem>
        {
            new() { Title = "版本更新公告与活动说明", Link = "https://example.com/announce", Date = "2026-10-01", Category = "公告" },
            new() { Title = "新版本活动现已开启", Link = "https://example.com/activity", Date = "2026-09-30", Category = "活动" },
            new() { Title = "开发组版本资讯", Link = "https://example.com/info", Date = "2026-09-29", Category = "资讯" },
        };
        var vm = new NoticesPageViewModel(
            () => new GameBiz("genshin_cn"),
            (_, _) => Task.FromResult<IReadOnlyList<GenShin_Launcher_Plus.Models.HoYoPlay.GameNewsItem>>(fixture),
            new GameNoticeReadStateService(Path.Combine(fixtureRoot, "read.json")),
            _ => true,
            (_, _) => { },
            _ => { });
        vm.RefreshAsync().GetAwaiter().GetResult();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = vm;
        RenderElement(page, 1100, 860, Path.Combine(output, "notices-1100.png"));
    }

    private static void RenderGachaPlus(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "GachaPlusPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-gacha-plus-preview");
        Directory.CreateDirectory(fixtureRoot);
        var archive = new GachaArchiveService(Path.Combine(fixtureRoot, "gacha.json"));
        archive.Merge(new[]
        {
            new GachaRow("hk4e", "10001", 8, new JObject { ["id"] = "100", ["uid"] = "10001", ["gacha_type"] = "301", ["rank_type"] = "3", ["name"] = "测试角色", ["time"] = "2026-09-20 10:00:00", ["item_id"] = "100", ["item_type"] = "character", ["is_up"] = false }),
            new GachaRow("hk4e", "10001", 8, new JObject { ["id"] = "101", ["uid"] = "10001", ["gacha_type"] = "301", ["rank_type"] = "5", ["name"] = "测试角色", ["time"] = "2026-09-21 10:00:00", ["item_id"] = "101", ["item_type"] = "character", ["is_up"] = true }),
            new GachaRow("hk4e", "10001", 8, new JObject { ["id"] = "102", ["uid"] = "10001", ["gacha_type"] = "301", ["rank_type"] = "3", ["name"] = "测试武器", ["time"] = "2026-09-22 10:00:00", ["item_id"] = "102", ["item_type"] = "weapon" }),
            new GachaRow("hk4e", "10001", 8, new JObject { ["id"] = "103", ["uid"] = "10001", ["gacha_type"] = "200", ["rank_type"] = "4", ["name"] = "测试武器", ["time"] = "2026-09-23 10:00:00", ["item_id"] = "103", ["item_type"] = "weapon" }),
        });
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        var vm = new GachaPlusViewModel(
            () => new GameBiz("genshin_cn"),
            archive,
            new GachaMetadataService(Path.Combine(fixtureRoot, "metadata.json")));
        vm.LoadAsync().GetAwaiter().GetResult();
        page.DataContext = vm;
        RenderElement(page, 1100, 960, Path.Combine(output, "gacha-plus-1100.png"));
    }

    private static void RenderBeyond(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "BeyondPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-beyond-preview");
        Directory.CreateDirectory(fixtureRoot);
        var archive = new GachaArchiveService(Path.Combine(fixtureRoot, "gacha.json"));
        archive.Merge(new[]
        {
            new GachaRow("hk4e_ugc", "10001", 8, new JObject { ["id"] = "201", ["uid"] = "10001", ["op_gacha_type"] = "1000", ["rank_type"] = "3", ["item_name"] = "星辉装扮", ["item_id"] = "201", ["item_type"] = "costume", ["time"] = "2026-09-20 10:00:00" }),
            new GachaRow("hk4e_ugc", "10001", 8, new JObject { ["id"] = "202", ["uid"] = "10001", ["op_gacha_type"] = "1000", ["rank_type"] = "4", ["item_name"] = "旅者装扮", ["item_id"] = "202", ["item_type"] = "costume", ["is_up"] = true, ["time"] = "2026-09-21 10:00:00" }),
            new GachaRow("hk4e_ugc", "10001", 8, new JObject { ["id"] = "203", ["uid"] = "10001", ["op_gacha_type"] = "2000", ["rank_type"] = "3", ["item_name"] = "活动装扮", ["item_id"] = "203", ["item_type"] = "costume", ["time"] = "2026-09-22 10:00:00" }),
            new GachaRow("hk4e_ugc", "10001", 8, new JObject { ["id"] = "204", ["uid"] = "10001", ["op_gacha_type"] = "2000", ["rank_type"] = "5", ["item_name"] = "限定装扮", ["item_id"] = "204", ["item_type"] = "costume", ["is_up"] = true, ["time"] = "2026-09-23 10:00:00" }),
            new GachaRow("hk4e_ugc", "10001", 8, new JObject { ["id"] = "205", ["uid"] = "10001", ["op_gacha_type"] = "2000", ["rank_type"] = "3", ["item_name"] = "星尘装扮", ["item_id"] = "205", ["item_type"] = "costume", ["time"] = "2026-09-24 10:00:00" }),
        });
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        var vm = new BeyondViewModel(
            () => new GameBiz("genshin_cn"),
            archive,
            new GenshinBeyondGachaService());
        vm.Link = "https://webstatic.mihoyo.com/hk4e/event/e20250716gacha/index.html?authkey=fixture&region=prod_gf_cn#/log";
        vm.LoadAsync().GetAwaiter().GetResult();
        page.DataContext = vm;
        RenderElement(page, 1100, 960, Path.Combine(output, "beyond-1100.png"));
    }

    private static void RenderTimePlus(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "TimePlusPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-time-plus-preview-" + Guid.NewGuid().ToString("N"));
        var service = new PlayTimeService(Path.Combine(fixtureRoot, "time"));
        DateTimeOffset now = DateTimeOffset.Now;
        service.ImportSessions(new[]
        {
            new PlaySession("genshin_cn", 101, now.AddDays(-28), now.AddDays(-28).AddHours(2.5), true),
            new PlaySession("genshin_cn", 102, now.AddDays(-8), now.AddDays(-8).AddMinutes(75), true),
            new PlaySession("starrail_global", 201, now.AddDays(-5), now.AddDays(-5).AddHours(3), true),
            new PlaySession("zzz_cn", 301, now.AddDays(-1), now.AddDays(-1).AddMinutes(48), true),
            new PlaySession("genshin_cn", 103, now.AddDays(-1), now.AddDays(-1).AddHours(1.5), true),
        });
        var vm = new TimePlusViewModel(() => new GameBiz("genshin_cn"), service);
        vm.LoadAsync().GetAwaiter().GetResult();
        vm.SelectedGranularity = vm.Granularities.Single(x => x.Range == PlayTimeChartRange.Weeks);
        vm.ImportPath = @"C:\Users\Public\playtime-history.csv";
        vm.ManualDateText = now.AddDays(-2).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        vm.ManualMinutesText = "60";
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = vm;
        RenderElement(page, 1100, 1120, Path.Combine(output, "time-plus-1100.png"));
    }

    private static void RenderGraphics(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "GraphicsPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-graphics-preview-" + Guid.NewGuid().ToString("N"));
        var session = new GenShin_Launcher_Plus.Core.LauncherSession(
            new GenShin_Launcher_Plus.Core.DataModel(Path.Combine(fixtureRoot, "settings.ini")));
        var profiles = new GraphicsProfileService(Path.Combine(fixtureRoot, "profiles"));
        profiles.Write(new GameBiz("genshin_cn"), "#4B7BEC");
        var vm = new GraphicsViewModel(
            () => new GameBiz("genshin_cn"),
            session,
            new GameSettingsService(),
            profiles,
            (_, _) => Task.FromResult<GameDXConfig?>(new GameDXConfig
            {
                EnableDXSwitch = true,
                UseDX12ByDefault = false,
                CmdArgs = "-use-d3d12",
            }));
        vm.LoadAsync().GetAwaiter().GetResult();
        vm.CustomArguments = "-screen-fullscreen 1 -force-gfx-direct";
        vm.EnableHDR = true;
        vm.MaxLuminance = 1200;
        vm.SceneLuminance = 300;
        vm.UiLuminance = 350;
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = vm;
        RenderElement(page, 1100, 1080, Path.Combine(output, "graphics-1100.png"));
    }

    private static void RenderBackgroundTasks(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "BackgroundTasksPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
            attribute.Remove();

        string fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-background-tasks-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var session = new GenShin_Launcher_Plus.Core.LauncherSession(
            new GenShin_Launcher_Plus.Core.DataModel(Path.Combine(fixtureRoot, "settings.ini")));
        var coordinator = new GameInstallCoordinator();
        var installService = new GameInstallService(session, coordinator);
        var runningGames = new RunningGameService(
            _ => null,
            new PreviewProcessSource(),
            new PreviewForegroundSource());

        var update = coordinator.AcquireAsync(new GameInstallIdentity(
            "genshin_cn", Path.Combine(fixtureRoot, "Genshin Impact"),
            "5.9.0", "6.0.0", GameDownloadMode.Chunk, Array.Empty<string>(), "cn",
            GameInstallOperation.Update)).GetAwaiter().GetResult();
        update.SetState(CoordinatedTaskState.Downloading, "正在下载游戏资源…", 42);
        var verify = coordinator.AcquireAsync(new GameInstallIdentity(
            "starrail_global", Path.Combine(fixtureRoot, "Star Rail"),
            "3.6.0", "3.6.0", GameDownloadMode.Auto, Array.Empty<string>(), "global",
            GameInstallOperation.Verify)).GetAwaiter().GetResult();
        verify.SetState(CoordinatedTaskState.Paused, "已暂停，等待继续。", 68);
        using (var hostProcess = Process.GetCurrentProcess())
        {
            runningGames.Registry.Add(new RunningGameInfo(
                new GameBiz("zzz_cn"), hostProcess.Id, hostProcess.ProcessName,
                hostProcess.StartTime.ToUniversalTime().Ticks, hostProcess.MainModule?.FileName, "绝区零"));
        }

        using var viewModel = new BackgroundTasksViewModel(coordinator, installService, runningGames, session);
        viewModel.Refresh();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = viewModel;
        RenderElement(page, 1100, 980, Path.Combine(output, "background-tasks-1100.png"));

        verify.Dispose();
        update.Dispose();
        runningGames.Dispose();
        try { if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true); } catch { }
    }

    private sealed class PreviewProcessSource : IRunningGameProcessSource
    {
        public IReadOnlyList<Process> EnumerateGameProcesses() => Array.Empty<Process>();
    }

    private sealed class PreviewForegroundSource : IForegroundWindowSource
    {
        public int GetForegroundProcessId() => 0;
        public nint GetForegroundWindowHandle() => 0;
    }

    private static void RenderFeaturePreviews(string root, string output)
    {
        foreach (string featureId in Array.Empty<string>())
        {
            var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "FeaturePreviewPage.xaml"));
            document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
            foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "KeyDown").ToList())
                attribute.Remove();
            var page = (FrameworkElement)XamlReader.Parse(document.ToString());
            page.DataContext = new FeaturePreviewViewModel(featureId);
            RenderElement(page, 1100, 900, Path.Combine(output, $"preview-{featureId}-1100.png"));
        }
    }

    private sealed class PreviewProtocolRegistry : GenShin_Launcher_Plus.Service.Shell.IProtocolRegistry
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public string? GetValue(string relativeKey, string name)
            => _values.TryGetValue(relativeKey + "|" + name, out string? value) ? value : null;
        public void SetValue(string relativeKey, string name, string value) => _values[relativeKey + "|" + name] = value;
        public void DeleteTree() => _values.Clear();
    }

    private sealed class PreviewPreferences : GenShin_Launcher_Plus.Service.Shell.IShellPreferences
    {
        public PreviewPreferences(string fixtureRoot)
        {
            DataRoot = Path.Combine(fixtureRoot, "UserData");
            BaseDirectory = fixtureRoot;
        }

        public bool ShowTrayIcon { get; set; } = true;
        public int CloseBehavior { get; set; } = 1;
        public bool TrayNotifications { get; set; } = true;
        public string DataRoot { get; set; }
        public string BaseDirectory { get; set; }
        public string? AccentColor { get; set; } = "#FF69B4";
        public void ApplyTray() { }
        public void ApplyAccent(string hex) => AccentColor = hex;
    }

    private sealed class PreviewBackgroundSource : GenShin_Launcher_Plus.Service.Shell.IBackgroundSource
    {
        public string ImagePath { get; set; } = "";

        public Task<IReadOnlyList<GenShin_Launcher_Plus.Service.Shell.BackgroundGalleryEntry>> LoadAsync(GameProfile profile, string gameBiz, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<GenShin_Launcher_Plus.Service.Shell.BackgroundGalleryEntry>>(new[]
            {
                new GenShin_Launcher_Plus.Service.Shell.BackgroundGalleryEntry("preview-image", "图片 1", ImagePath, null, ImagePath, false, null),
                new GenShin_Launcher_Plus.Service.Shell.BackgroundGalleryEntry("preview-video", "视频 1", ImagePath, ImagePath, ImagePath, true, null),
            });

        public Task<string?> CacheAsync(string url, string gameId, CancellationToken ct) => Task.FromResult<string?>(ImagePath);
        public Task<string?> PrepareVideoAsync(string cachedPath, string gameId, string? sourceUrl, CancellationToken ct) => Task.FromResult<string?>(cachedPath);
    }

    private sealed class PreviewBackgroundPresenter : GenShin_Launcher_Plus.Service.Shell.IBackgroundPresenter
    {
        public GenShin_Launcher_Plus.Service.Shell.BackgroundPlaybackState Playback { get; } = new();
        public void ApplyImage(string? path) => Playback.DetachVideo();
        public void ApplyVideo(string videoPath, string? overlayImagePath, string? fallbackImagePath) => Playback.AttachVideo(videoPath);
        public void ApplyResource(string uriString) => Playback.DetachVideo();
        public void ApplyAudioState() { }
        public void SetPaused(bool paused)
        {
            if (paused) Playback.Pause();
            else Playback.Play();
        }
        public void ReportFailure(string message) => Playback.ReportDeviceError(message);
    }

    private static void RenderShellTools(string root, string output)
    {
        string xamlPath = Path.Combine(root, "GenShin_Launcher_Plus", "Views", "ShellToolsPage.xaml");
        VerifyAccessibility(xamlPath, "ShellToolsPage");
        var document = XDocument.Load(xamlPath);
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(x => x.Name.LocalName is "Click" or "KeyDown").ToList())
            attribute.Remove();

        var fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-b7-preview");
        Directory.CreateDirectory(fixtureRoot);

        foreach (var (section, fileName, prepare) in new (string, string, Action<ShellToolsPageViewModel>?)[]
                 {
                     ("download-settings", "shell-tools-1100-expanded.png", null),
                     ("update", "shell-update-1100-expanded.png", vm => { vm.RunPlatformAudit(); vm.RunPortAudit(); }),
                     ("feedback", "shell-feedback-1100-expanded.png", vm => vm.CollectFeedback()),
                 })
        {
            var page = (FrameworkElement)XamlReader.Parse(document.ToString());
            var viewModel = CreateShellToolsViewModel(root, fixtureRoot, section);
            page.DataContext = viewModel;
            prepare?.Invoke(viewModel);
            RenderElement(page, 1100, 760, Path.Combine(output, fileName));
        }
    }

    private static ShellToolsPageViewModel CreateShellToolsViewModel(string root, string fixtureRoot, string section)
    {
        var toolbox = new GenShin_Launcher_Plus.Service.Shell.ToolboxSettingsService(Path.Combine(fixtureRoot, "Toolbox.json"));
        return new ShellToolsPageViewModel(
            section,
            new GenShin_Launcher_Plus.Service.Shell.UserDataMigrationService(
                Path.Combine(fixtureRoot, "UserDataLocation.json"),
                Path.Combine(fixtureRoot, "migration.journal.json")),
            GenShin_Launcher_Plus.Service.Shell.CacheCleanupService.CreateDefault(baseDirectory: fixtureRoot),
            toolbox,
            new GenShin_Launcher_Plus.Service.Shell.UrlProtocolService(new PreviewProtocolRegistry(), () => Environment.ProcessPath ?? "GLP.exe"),
            new GenShin_Launcher_Plus.Service.Shell.StartupHealthService(
                fixtureRoot, _ => null, () => false, Path.Combine(fixtureRoot, "UserData")),
            new PreviewPreferences(fixtureRoot),
            auditRoot: root);
    }

    private static void RenderBackgroundGallery(string root, string output)
    {
        string xamlPath = Path.Combine(root, "GenShin_Launcher_Plus", "Views", "BackgroundGalleryPage.xaml");
        VerifyAccessibility(xamlPath, "BackgroundGalleryPage");
        var document = XDocument.Load(xamlPath);
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes()
                     .Where(x => x.Name.LocalName is "Click" or "ImageFailed" or "KeyDown").ToList())
            attribute.Remove();
        foreach (var attribute in document.Descendants().Attributes("SelectedIndex").ToList())
            attribute.Value = attribute.Value.Replace("}", ", Mode=OneWay}");
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-b7-preview", "gallery");
        Directory.CreateDirectory(fixtureRoot);
        string image = Path.Combine(fixtureRoot, "background.png");
        if (!File.Exists(image))
            File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADUlEQVR42mNk+M/wHwAF/gL+U4r7WQAAAABJRU5ErkJggg=="));
        var source = new PreviewBackgroundSource { ImagePath = image };
        var vm = new BackgroundGalleryPageViewModel(
            source,
            new PreviewBackgroundPresenter(),
            new GenShin_Launcher_Plus.Service.Shell.ToolboxSettingsService(Path.Combine(fixtureRoot, "Toolbox.json")),
            new PreviewPreferences(fixtureRoot),
            () => GameProfiles.Genshin,
            () => "genshin_cn");
        // Load before binding so the collection is filled on this thread.
        vm.LoadAsync().GetAwaiter().GetResult();
        vm.SelectedIndex = 0;
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = vm;
        RenderElement(page, 1100, 760, Path.Combine(output, "background-gallery-1100-expanded.png"));
    }

    private static void RenderRuntimeTools(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "RuntimeToolsPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "Click").ToList())
            attribute.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x =>
                     x.Value.Contains("{Binding", StringComparison.Ordinal) &&
                     new[] { "OverlayVisible", "HotkeyVisible", "ControllerVisible", "CloudGachaVisible" }.Any(name => x.Value.Contains(name, StringComparison.Ordinal))).ToList())
            attribute.Value = attribute.Value.Replace("}", ", Mode=OneWay}");
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-b6-preview");
        var folders = new ScreenshotFolderService(Path.Combine(fixtureRoot, "config"), Path.Combine(fixtureRoot, "captures"));
        var settings = new ScreenshotSettingsService(folders.StorageRoot, folders.DefaultOutputDirectory);
        var running = new RunningGameService(_ => null);
        var vm = new RuntimeToolsPageViewModel(
            "hotkeys",
            new HotkeyService(_ => null, (_, _) => { }),
            new GamepadService(running),
            running,
            new OverlayService(running, new ScreenCaptureService(settings)),
            new CloudGachaService(),
            new GachaArchiveService(Path.Combine(fixtureRoot, "gacha.json")),
            () => new GameBiz("genshin_cn"));
        vm.HotkeyStatusText = "快捷键已保存并生效。";
        page.DataContext = vm;
        RenderElement(page, 1100, 760, Path.Combine(output, "runtime-tools-1100-expanded.png"));
    }

    private static void RenderScreenshotTools(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "ScreenshotToolsPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName == "Click").ToList()) attribute.Remove();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-b5-preview");
        var folders = new ScreenshotFolderService(Path.Combine(fixtureRoot, "config"), Path.Combine(fixtureRoot, "captures"));
        var gameScreenshotRoot = Path.Combine(fixtureRoot, "game", "ScreenShot");
        Directory.CreateDirectory(gameScreenshotRoot);
        folders.EnsureFolder(gameScreenshotRoot, "原神截图", true);
        var settings = new ScreenshotSettingsService(folders.StorageRoot, folders.DefaultOutputDirectory);
        var vm = new ScreenshotToolsPageViewModel(folders, settings, new ScreenCaptureService(settings), new ScreenshotImageService());
        vm.StatusText = "已保存设置；示例目录可用，HDR 将在不支持时回退为 SDR。";
        page.DataContext = vm;
        RenderElement(page, 1100, 760, Path.Combine(output, "screenshot-tools-1100-expanded.png"));
    }

    private static void RenderScreenshots(string root, string output)
    {
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "ScreenshotsPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Name.LocalName is "Click" or "PreviewKeyDown" or "PreviewMouseMove" or "SelectionChanged" or "MouseLeftButtonDown").ToList()) attribute.Remove();
        foreach (var setter in document.Descendants().Where(x => x.Name.LocalName == "EventSetter").ToList()) setter.Remove();
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        var vm = new ScreenshotsPageViewModel
        {
            Title = "游戏截图",
            BackToolTip = "返回",
            LoadingText = "正在加载…",
            EmptyText = "没有找到截图",
            FolderStatus = "2 个图库目录 · 自动监听已开启",
            IsLoading = Visibility.Collapsed,
            IsEmpty = Visibility.Collapsed,
        };
        var today = new ScreenshotDayGroup(DateTime.Today, 2);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "glp-b5-preview", "images");
        Directory.CreateDirectory(fixtureRoot);
        var image = Path.Combine(fixtureRoot, "capture-20260920.png");
        if (!File.Exists(image)) File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADUlEQVR42mNk+M/wHwAF/gL+U4r7WQAAAABJRU5ErkJggg=="));
        today.Items.Add(new ScreenshotItem(image));
        today.Items.Add(new ScreenshotItem(image));
        vm.Groups.Add(today);
        page.DataContext = vm;
        RenderElement(page, 1100, 760, Path.Combine(output, "screenshots-1100-expanded.png"));
    }

    private static void RenderElement(FrameworkElement element, int width, int height, string path)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void RenderCommunity(string root, string output)
    {
        const int width = 1100;
        const int height = 760;
        var document = XDocument.Load(Path.Combine(root, "GenShin_Launcher_Plus", "Views", "CommunityRecordsPage.xaml"));
        document.Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        foreach (var attribute in document.Descendants().Attributes().Where(x => x.Value.Contains("{Binding", StringComparison.Ordinal) &&
            new[] { "SelectedRegion", "SelectedAccount", "SelectedRole", "SelfQueryUrl", "SelectedQueryType" }.Any(name => x.Value.Contains(name, StringComparison.Ordinal))).ToList())
            attribute.Value = attribute.Value.Replace("}", ", Mode=OneWay}");
        var page = (FrameworkElement)XamlReader.Parse(document.ToString());
        page.DataContext = new
        {
            ContextLabel = "genshin · 社区数据",
            Title = "米游社 / HoYoLAB 账号",
            Description = "数据按区域、社区账号、游戏角色和期次隔离。",
            IsSelfQuery = true,
            Regions = new[] { "China", "Global" },
            SelectedRegion = "China",
            Accounts = new[] { new { Nickname = "测试社区账号" } },
            Roles = new[] { new { Nickname = "原神角色 100000001" } },
            SelfQueryUrl = "https://webstatic.mihoyo.com/event/user-game-search/hk4e/index.html?authkey=fixture-token",
            QueryTypes = new[] { "GenshinPrimogem", "GenshinCrystal", "GenshinResin" },
            SelectedQueryType = "GenshinPrimogem",
            SelfQueryStatus = "已接受来自官方的 China 查询链接，可开始拉取。",
            SelfQueryItems = new[]
            {
                new { Name = "资源", Action = "活动获取", Amount = 100L, Time = "2026-09-20 12:00:00" },
                new { Name = "资源", Action = "任务消耗", Amount = -20L, Time = "2026-09-19 18:00:00" },
            },
            Status = "资源查询完成，只保留当前会话凭据。",
            ErrorText = string.Empty,
            LoginUrl = "https://user.miyoushe.com/",
            HasItems = false,
            HasSelfQueryItems = true,
            HasLoginSession = true,
            IsBusy = false,
        };
        page.Measure(new Size(width, height));
        page.Arrange(new Rect(0, 0, width, height));
        page.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(page);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(output, "community-self-query-1100-expanded.png"));
        encoder.Save(file);
    }

    /// <summary>
    /// Accessibility audit for the pages added by B7: icon-only buttons and controls
    /// without visible text must carry an automation name, and every page must offer
    /// an Escape shortcut back to the previous page.
    /// </summary>
    private static void VerifyAccessibility(string xamlPath, string pageName)
    {
        var document = XDocument.Load(xamlPath);
        var offenders = new List<string>();
        foreach (var element in document.Descendants())
        {
            string? automationName = element.Attribute("AutomationProperties.Name")?.Value;
            switch (element.Name.LocalName)
            {
                case "Button":
                    if (string.IsNullOrWhiteSpace(automationName) && !HasReadableText(element.Attribute("Content")?.Value))
                        offenders.Add("Button");
                    break;
                case "Slider":
                case "Image":
                    if (string.IsNullOrWhiteSpace(automationName)) offenders.Add(element.Name.LocalName);
                    break;
            }
        }
        if (offenders.Count > 0)
            throw new InvalidOperationException($"{pageName} 缺少可访问名称：{string.Join(", ", offenders)}。");

        bool hasEscape = document.Descendants().Any(x => x.Attribute("KeyDown") is not null);
        if (!hasEscape)
            throw new InvalidOperationException($"{pageName} 未提供键盘返回（Esc）入口。");
    }

    /// <summary>True when the text carries a real label rather than only an icon glyph.</summary>
    private static bool HasReadableText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        return content.Any(c => char.IsLetterOrDigit(c) && c < '\uE000');
    }

    private static FrameworkElement ReadPage(string root, string name) => ShellFixture.ReadPage(root, name);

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
