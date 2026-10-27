using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Screenshot;
using GenShin_Launcher_Plus.ViewModels;

internal static class B5Tests
{
    private const string OnePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADUlEQVR42mNk+M/wHwAF/gL+U4r7WQAAAABJRU5ErkJggg==";

    public static async Task RunAsync(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b5-" + Guid.NewGuid().ToString("N"));
        var configRoot = Path.Combine(root, "config");
        var outputRoot = Path.Combine(root, "converted");
        var first = Path.Combine(root, "game-a", "ScreenShot");
        var second = Path.Combine(root, "backup", "Screenshots");
        var nested = Path.Combine(second, "2026", "09");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(nested);

        var firstImage = Path.Combine(first, "same.png");
        var secondImage = Path.Combine(nested, "same.png");
        var corrupt = Path.Combine(first, "corrupt.png");
        File.WriteAllBytes(firstImage, Convert.FromBase64String(OnePixelPng));
        File.WriteAllBytes(secondImage, Convert.FromBase64String(OnePixelPng));
        File.WriteAllBytes(corrupt, new byte[] { 1, 2, 3, 4 });

        using var library = new ScreenshotLibraryService();
        try
        {
            var folders = new ScreenshotFolderService(configRoot, outputRoot);
            check("B5 persists the first screenshot folder", folders.TryAddFolder(first, "游戏截图", true, out _, out _));
            check("B5 de-duplicates repeated screenshot folders", folders.TryAddFolder(first, "游戏截图", false, out _, out _)
                && folders.Folders.Count == 1);
            check("B5 records an unavailable external folder without scanning it", folders.TryAddFolder(Path.Combine(root, "unplugged"), "外接盘", false, out _, out _)
                && folders.GetWarnings().Count == 1);
            check("B5 persists and reloads folder configuration", File.Exists(Path.Combine(configRoot, "folders.json"))
                && new ScreenshotFolderService(configRoot, outputRoot).Folders.Count == 2);
            check("B5 removes configuration without deleting source images", folders.RemoveFolder(first)
                && File.Exists(firstImage) && !folders.Folders.Any(x => x.FolderPath == Path.GetFullPath(first)));
            folders.EnsureFolder(first, "游戏截图", true);
            folders.EnsureFolder(second, "备份图库", true);
            check("B5 persists and toggles the backup-directory marker", folders.SetBackup(first, false)
                && !new ScreenshotFolderService(configRoot, outputRoot).Folders.First(x => x.FolderPath == Path.GetFullPath(first)).IsBackup
                && folders.SetBackup(first, true));

            var scan = await library.ScanAsync(folders.GetEnabledPaths());
            check("B5 scans multiple folders recursively off the UI thread", scan.Count == 3 && scan.Any(x => x.FilePath == secondImage));

            var vm = new ScreenshotsPageViewModel(library);
            await vm.LoadScreenshotsAsync(folders.GetEnabledPaths());
            check("B5 builds a date index across all configured folders", vm.ItemCount == 3 && vm.Groups.Count == 1);

            var watcherSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, ScreenshotLibraryChangedEventArgs args)
            {
                if (args.Path?.EndsWith("watch.png", StringComparison.OrdinalIgnoreCase) == true)
                    watcherSignal.TrySetResult(true);
            }
            library.Changed += OnChanged;
            library.StartWatching(folders.GetEnabledPaths());
            var watched = Path.Combine(first, "watch.png");
            File.WriteAllBytes(watched, Convert.FromBase64String(OnePixelPng));
            bool watcherFired = await watcherSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("B5 refreshes on a new screenshot file", watcherFired);
            library.Changed -= OnChanged;
            library.StopWatching();

            var imageService = new ScreenshotImageService();
            var metadata = imageService.ReadMetadata(firstImage);
            check("B5 reads image dimensions and format metadata", metadata.Error == null && metadata.PixelWidth == 1 && metadata.PixelHeight == 1 && metadata.Format == "PNG");
            var corruptMetadata = imageService.ReadMetadata(corrupt);
            check("B5 keeps corrupt images visible as failed metadata instead of crashing the scan", corruptMetadata.Error != null);
            var dragData = ScreenshotImageService.CreateDragData(new[] { new ScreenshotItem(firstImage), new ScreenshotItem(secondImage) });
            check("B5 creates a multi-file drag payload without copying source bytes", dragData.GetDataPresent(System.Windows.DataFormats.FileDrop)
                && ((string[]?)dragData.GetData(System.Windows.DataFormats.FileDrop))?.Length == 2);

            var viewer = new ScreenshotViewerState();
            viewer.SetCount(3);
            viewer.SetIndex(2);
            viewer.ChangeZoom(10);
            check("B5 clamps viewer zoom and keyboard navigation state", viewer.Zoom == 4 && !viewer.Move(1) && viewer.Move(-1) && viewer.Index == 1);

            var settings = new ScreenshotSettingsService(configRoot, outputRoot);
            settings.Update(x =>
            {
                x.Format = ScreenshotOutputFormat.Jpeg;
                x.Quality = 0;
                x.MaxDecodeWidth = 1;
                x.RequestHdr = true;
            });
            var reloadedSettings = new ScreenshotSettingsService(configRoot, outputRoot).Snapshot();
            check("B5 clamps and persists capture encoding settings", reloadedSettings.Format == ScreenshotOutputFormat.Jpeg
                && reloadedSettings.Quality == 1 && reloadedSettings.MaxDecodeWidth == 256 && reloadedSettings.RequestHdr);

            var conversion = await imageService.ConvertAsync(
                new[] { firstImage, secondImage, corrupt },
                new ScreenshotConversionOptions(ScreenshotOutputFormat.Jpeg, 80, outputRoot, MaxConcurrency: 2));
            check("B5 converts valid mixed inputs and summarizes corrupt input", conversion.Converted == 2 && conversion.Failed == 1 && conversion.Failures.Count == 1);
            check("B5 keeps source files after conversion failure", File.Exists(firstImage) && File.Exists(secondImage) && File.Exists(corrupt));
            check("B5 uses independent names for same-name conversion outputs", Directory.GetFiles(outputRoot, "same*.jpg").Length == 2);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var cancelledResult = await imageService.ConvertAsync(new[] { firstImage, secondImage },
                new ScreenshotConversionOptions(ScreenshotOutputFormat.Png, 80, Path.Combine(root, "cancelled")),
                cancellationToken: cancelled.Token);
            check("B5 cancellation leaves sources and reports cancelled work", cancelledResult.Cancelled == 2 && File.Exists(firstImage) && File.Exists(secondImage));

            check("B5 capture backend reports HDR capability honestly", !ScreenCaptureService.IsHdrCaptureSupported
                && !ScreenCaptureService.TryGetWindowBounds(0, out _));
            check("B5 exposes the capture feature as an executable route", LauncherFeatureCatalog.All.First(x => x.Id == "capture").Destination == "capture");
        }
        finally
        {
            library.StopWatching();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
