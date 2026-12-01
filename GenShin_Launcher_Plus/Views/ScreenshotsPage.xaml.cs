using System;
using System.Windows;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Helper;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;
using GenShin_Launcher_Plus.Service.Screenshot;

namespace GenShin_Launcher_Plus.Views
{
    public partial class ScreenshotsPage : UserControl
    {
        private readonly ScreenshotsPageViewModel _vm;
        private ScrollViewer? _scrollViewer;
        private bool _initialized;
        private CancellationTokenSource? _loadCancellation;
        private CancellationTokenSource? _refreshCancellation;
        private ScreenshotLibraryService? _libraryService;
        private ScreenshotFolderService? _folderService;
        private ScreenshotImageService? _imageService;
        private readonly ScreenshotViewerState _viewerState = new();
        private Point _dragStart;
        private bool _dragArmed;
        private ScreenshotItem? _viewerItem;

        public ScreenshotsPage()
        {
            InitializeComponent();
            _libraryService = App.Current.Services.GetRequiredService<ScreenshotLibraryService>();
            _folderService = App.Current.Services.GetRequiredService<ScreenshotFolderService>();
            _imageService = App.Current.Services.GetRequiredService<ScreenshotImageService>();
            _vm = new ScreenshotsPageViewModel(_libraryService);
            DataContext = _vm;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            _initialized = true;
            _loadCancellation = new CancellationTokenSource();
            var token = _loadCancellation.Token;

            _vm.BackCommand = new RelayCommand(() =>
                App.Current.ThisMainWindow.NavigateBack());

            var lang = App.Current.Language;
            _vm.Title = lang?.NavScreenshotsText ?? "Screenshots";
            _vm.BackToolTip = lang?.BackToolTip ?? "Back";
            _vm.LoadingText = lang?.DownProgress ?? "Loading...";
            _vm.EmptyText = lang?.ScreenPathErr ?? "No screenshots found";

            var gameBiz = App.Current.DataModel.ActiveGameBiz;
            var gamePath = App.Current.DataModel.GetExactGamePath(gameBiz);
            var defaultFolder = App.Current.DataModel.ActiveGame.ScreenshotDirectory ?? "ScreenShot";
            try
            {
                var fallbackPath = System.IO.Path.Combine(gamePath, defaultFolder);
                if (!string.IsNullOrWhiteSpace(gamePath) && System.IO.Directory.Exists(gamePath))
                    _folderService!.EnsureFolder(fallbackPath, "游戏截图", isBackup: true);
                var folders = _folderService!.Folders;
                _vm.SetFolderStatus(_folderService.GetWarnings(), folders.Count);
                await _vm.LoadScreenshotsAsync(folders.Where(x => x.IsEnabled).Select(x => x.FolderPath), token);
                _scrollViewer = FindScrollViewer(ImageListBox);
                if (_scrollViewer != null) UpdateVisibleRange();
                // Display local screenshots before waiting for optional remote paths.
                try
                {
                    var config = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
                    token.ThrowIfCancellationRequested();
                    var screenshotPath = string.IsNullOrWhiteSpace(gamePath) ? null : HoYoPlayApiService.ResolveSafeChildPath(
                        gamePath, config?.ScreenshotDirectory ?? defaultFolder);
                    if (screenshotPath != null && screenshotPath != fallbackPath)
                    {
                        _folderService.EnsureFolder(screenshotPath, "游戏截图配置目录", isBackup: true);
                        folders = _folderService.Folders;
                        await _vm.LoadScreenshotsAsync(folders.Where(x => x.IsEnabled).Select(x => x.FolderPath), token);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* Offline metadata must not hide local screenshots. */ }
                token.ThrowIfCancellationRequested();
                _libraryService.StartWatching(folders.Where(x => x.IsEnabled).Select(x => x.FolderPath));
                _libraryService.Changed += OnLibraryChanged;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Logger.Warn($"Cannot load screenshots: {ex.Message}", "Screenshots");
                _vm.IsLoading = Visibility.Collapsed;
                _vm.IsEmpty = Visibility.Visible;
                return;
            }

            _scrollViewer = FindScrollViewer(ImageListBox);
            if (_scrollViewer != null)
            {
                _scrollViewer.ScrollChanged += OnScrollChanged;
                UpdateVisibleRange();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _refreshCancellation = null;
            if (_libraryService != null)
            {
                _libraryService.Changed -= OnLibraryChanged;
                _libraryService.StopWatching();
            }
            _initialized = false;
            _vm?.UnloadAll();
            if (_scrollViewer != null)
                _scrollViewer.ScrollChanged -= OnScrollChanged;
        }

        private async void OnLibraryChanged(object? sender, ScreenshotLibraryChangedEventArgs e)
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (e.Kind == ScreenshotLibraryChangeKind.Overflowed)
                _vm.FolderStatus = "图库监听缓冲区溢出，正在完整重扫。";
            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _refreshCancellation = new CancellationTokenSource();
            var token = _refreshCancellation.Token;
            try
            {
                await Task.Delay(220, token);
                var operation = Dispatcher.InvokeAsync(() => RefreshLibraryAsync(token));
                await operation.Task.Unwrap();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn($"Cannot refresh screenshot library: {ex.Message}", "Screenshots");
            }
        }

        private async Task RefreshLibraryAsync(CancellationToken token)
        {
            if (_folderService == null || _libraryService == null) return;
            var folders = _folderService.Folders;
            _vm.SetFolderStatus(_folderService.GetWarnings(), folders.Count);
            await _vm.LoadScreenshotsAsync(folders.Where(x => x.IsEnabled).Select(x => x.FolderPath), token);
            _libraryService.StartWatching(folders.Where(x => x.IsEnabled).Select(x => x.FolderPath));
            UpdateVisibleRange();
        }

        private void DateJump_Click(object sender, RoutedEventArgs e)
        {
            if (!DateTime.TryParse(DateJumpTextBox.Text, out var date))
            {
                _vm.FolderStatus = "日期格式无效，请输入 YYYY-MM-DD。";
                return;
            }
            var index = _vm.FindGroupIndex(date);
            if (index < 0)
            {
                _vm.FolderStatus = $"没有找到 {date:yyyy-MM-dd} 的截图。";
                return;
            }
            ImageListBox.ScrollIntoView(_vm.Groups[index]);
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            UpdateVisibleRange();
        }

        private void UpdateVisibleRange()
        {
            if (_scrollViewer == null || _vm.Groups.Count == 0) return;

            double viewportHeight = _scrollViewer.ViewportHeight;
            double verticalOffset = _scrollViewer.VerticalOffset;
            double extentHeight = _scrollViewer.ExtentHeight;

            if (extentHeight <= 0) return;

            double scrollCenter = verticalOffset + viewportHeight / 2;
            int centerGroup = (int)(scrollCenter / extentHeight * _vm.Groups.Count);
            centerGroup = Math.Max(0, Math.Min(centerGroup, _vm.Groups.Count - 1));

            _vm.UpdateVisibleRange(centerGroup, _vm.Groups.Count);
        }

        // --- Image preview overlay ---

        private void Thumbnail_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe) return;
            if (fe.DataContext is not ScreenshotItem item) return;

            if (_vm.IsMultiSelect || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                item.IsSelected = !item.IsSelected;
                _vm.NotifySelectionChanged();
                e.Handled = true;
                return;
            }

            OpenViewer(item);
            _dragStart = e.GetPosition(this);
            _dragArmed = true;
            e.Handled = true;
        }

        private void OpenViewer(ScreenshotItem item)
        {
            _viewerItem = item;
            _viewerState.SetCount(_vm.ItemCount);
            _viewerState.SetIndex(_vm.GetIndex(item));
            _viewerState.SetZoom(1);
            LoadViewerItem(item);
            ImageOverlay.Visibility = Visibility.Visible;
            ImageOverlay.Focus();
        }

        private void LoadViewerItem(ScreenshotItem item)
        {
            try
            {
                var bmp = _imageService!.LoadPreview(item.FilePath, 4096);
                OverlayImage.Source = bmp;
            }
            catch
            {
                OverlayImage.Source = item.Thumbnail;
            }

            OverlayFileName.Text = item.FileName;
            OverlayFileDate.Text = $"{item.SaveTime:yyyy-MM-dd HH:mm:ss} · {item.FileSizeText}";
            var metadata = _imageService?.ReadMetadata(item.FilePath);
            OverlayMeta.Text = metadata?.Error != null
                ? $"元信息读取失败：{metadata.Error}"
                : metadata == null ? string.Empty : $"{metadata.SizeText} · {metadata.Format} · {metadata.FrameCount} 帧{(metadata.IsHdr ? " · HDR" : " · SDR")}";
            ApplyViewerZoom();
        }

        private void ApplyViewerZoom()
        {
            if (OverlayImage.LayoutTransform is not ScaleTransform scale)
            {
                scale = new ScaleTransform();
                OverlayImage.LayoutTransform = scale;
            }
            scale.ScaleX = _viewerState.Zoom;
            scale.ScaleY = _viewerState.Zoom;
            ZoomText.Text = $"{_viewerState.Zoom * 100:0}%";
        }

        private void ViewerPrevious_Click(object sender, RoutedEventArgs e)
        {
            if (_viewerState.Move(-1) && _vm.GetItemAt(_viewerState.Index) is { } item)
            {
                _viewerItem = item;
                LoadViewerItem(item);
            }
        }

        private void ViewerNext_Click(object sender, RoutedEventArgs e)
        {
            if (_viewerState.Move(1) && _vm.GetItemAt(_viewerState.Index) is { } item)
            {
                _viewerItem = item;
                LoadViewerItem(item);
            }
        }

        private void ViewerZoomOut_Click(object sender, RoutedEventArgs e)
        {
            _viewerState.ChangeZoom(-0.25);
            ApplyViewerZoom();
        }

        private void ViewerZoomIn_Click(object sender, RoutedEventArgs e)
        {
            _viewerState.ChangeZoom(0.25);
            ApplyViewerZoom();
        }

        private void ViewerCopy_Click(object sender, RoutedEventArgs e)
        {
            if (_viewerItem != null && _imageService != null)
                OverlayStatus.Text = _imageService.TryCopyToClipboard(_viewerItem, out var message) ? message : message;
        }

        private void CopySelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = _vm.SelectedItems;
            if (selected.Count == 0)
            {
                OverlayStatus.Text = "请先勾选要复制的图片。";
                return;
            }
            try
            {
                var data = ScreenshotImageService.CreateDragData(selected);
                Clipboard.SetDataObject(data, true);
                OverlayStatus.Text = $"已复制 {selected.Count} 张图片。";
            }
            catch (Exception ex) { OverlayStatus.Text = $"复制失败：{ex.Message}"; }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            _ = RefreshLibraryAsync(CancellationToken.None);
        }

        private void OpenTools_Click(object sender, RoutedEventArgs e)
        {
            App.Current.ThisMainWindow.ViewModel.OpenFeatureCommand.Execute("capture");
        }

        private async void BatchConvert_Click(object sender, RoutedEventArgs e)
        {
            var selected = _vm.SelectedItems.Select(x => x.FilePath).ToArray();
            if (selected.Length == 0)
            {
                _vm.IsMultiSelect = true;
                _vm.FolderStatus = "请先选择需要转换的截图。";
                return;
            }
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 PNG 输出文件夹（保留原图）" };
            if (dialog.ShowDialog() != true) return;
            if (sender is Button button) button.IsEnabled = false;
            try
            {
                var result = await _imageService!.ConvertAsync(selected,
                    new ScreenshotConversionOptions(ScreenshotOutputFormat.Png, 100, dialog.FolderName),
                    cancellationToken: _loadCancellation?.Token ?? CancellationToken.None);
                _vm.FolderStatus = $"转换完成：成功 {result.Converted}，失败 {result.Failed}。原图已保留。";
            }
            catch (OperationCanceledException) { _vm.FolderStatus = "转换已取消。"; }
            catch (Exception) { _vm.FolderStatus = "转换失败，请检查输出文件夹。"; }
            finally { if (sender is Button completed) completed.IsEnabled = true; }
        }

        private void ImageListBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(this);
            if (Math.Abs(point.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragArmed = false;
            var selected = _vm.SelectedItems;
            if (selected.Count > 0)
                DragDrop.DoDragDrop(ImageListBox, ScreenshotImageService.CreateDragData(selected), DragDropEffects.Copy);
        }

        private void SelectionChanged(object sender, RoutedEventArgs e)
        {
            _vm.NotifySelectionChanged();
        }

        private void ImageOverlay_Click(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource == ImageOverlay) CloseOverlay();
        }

        private void ViewerClose_Click(object sender, RoutedEventArgs e) => CloseOverlay();

        private void ImageOverlay_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseOverlay();
                e.Handled = true;
            }
            else if (e.Key == Key.Left) ViewerPrevious_Click(sender, new RoutedEventArgs());
            else if (e.Key == Key.Right) ViewerNext_Click(sender, new RoutedEventArgs());
            else if (e.Key is Key.Add or Key.OemPlus) { _viewerState.ChangeZoom(0.25); ApplyViewerZoom(); }
            else if (e.Key is Key.Subtract or Key.OemMinus) { _viewerState.ChangeZoom(-0.25); ApplyViewerZoom(); }
        }

        private void CloseOverlay()
        {
            ImageOverlay.Visibility = Visibility.Collapsed;
            OverlayImage.Source = null;
            _viewerItem = null;
            _dragArmed = false;
        }

        // --- Helpers ---

        private static ScrollViewer? FindScrollViewer(DependencyObject parent)
        {
            if (parent is ScrollViewer sv) return sv;
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                var result = FindScrollViewer(child);
                if (result != null) return result;
            }
            return null;
        }
    }
}
