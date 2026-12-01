using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using GenShin_Launcher_Plus.ViewModels;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using LibVLCSharp.Shared;

namespace GenShin_Launcher_Plus
{
    public partial class MainWindow : Wpf.Ui.Controls.FluentWindow, Service.Shell.IBackgroundPresenter
    {
        public MainWindowViewModel ViewModel { get; }
        private bool _navigatingBack;
        private bool _exitRequested;

        public MainWindow()
        {
            InitializeComponent();
            App.Current.ThisMainWindow = this;
            ViewModel = App.Current.Services.CreateMainWindowViewModel(this);
            DataContext = ViewModel;
            Loaded += (_, _) => ViewModel.RefreshAccountOptions();
            Activated += (_, _) => ViewModel.RefreshAccountOptionsPreservingSelection();

            double cfgW = App.Current.DataModel.MainWidth;
            double cfgH = App.Current.DataModel.MainHeight;
            double screenW = SystemParameters.PrimaryScreenWidth;
            double screenH = SystemParameters.PrimaryScreenHeight;
            if (cfgW <= 0) cfgW = screenW * 0.5;
            if (cfgH <= 0) cfgH = screenH * 0.5;
            Width = cfgW;
            Height = cfgH;

            IsVisibleChanged += (_, _) => ApplyBackgroundResourcePolicy();
            StateChanged += (_, _) => ApplyBackgroundResourcePolicy();
            Closed += (_, _) =>
            {
                Interlocked.Increment(ref _backgroundRequestId);
                StopVideoPlayback();
                _ = DisposeVlcAsync();
            };
        }

        // ==================== Close behaviour (B7-07) ====================

        /// <summary>Marks the close as a real exit; the tray menu and the explicit exit path call this first.</summary>
        public void RequestExit() => _exitRequested = true;

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            var behavior = (Service.Shell.CloseBehavior)Math.Clamp(App.Current.DataModel.CloseBehaviorSetting, 0, 2);
            var decision = Service.Shell.CloseBehaviorPolicy.Decide(behavior, _exitRequested, AnyInstallTaskActive());
            switch (decision.Action)
            {
                case Service.Shell.WindowCloseAction.HideToTray:
                    e.Cancel = true;
                    Hide();
                    App.Current?.ShowTrayHint(decision.Warning);
                    return;
                case Service.Shell.WindowCloseAction.MinimizeToTaskbar:
                    e.Cancel = true;
                    WindowState = WindowState.Minimized;
                    return;
                default:
                    base.OnClosing(e);
                    return;
            }
        }

        private static bool AnyInstallTaskActive()
        {
            var coordinator = Service.GameInstallCoordinator.Shared;
            return Models.GameProfiles.All.Any(profile => coordinator.HasActiveTaskForProduct(profile.Id));
        }

        Service.Shell.BackgroundPlaybackState Service.Shell.IBackgroundPresenter.Playback => BackgroundPlayback;

        void Service.Shell.IBackgroundPresenter.ApplyImage(string? path) => SetBackgroundImage(path ?? "");

        void Service.Shell.IBackgroundPresenter.ApplyVideo(string videoPath, string? overlayImagePath, string? fallbackImagePath)
            => SetBackgroundVideo(videoPath, overlayImagePath, fallbackImagePath);

        void Service.Shell.IBackgroundPresenter.ApplyResource(string uriString) => SetBackgroundResource(uriString);

        void Service.Shell.IBackgroundPresenter.ApplyAudioState() => ApplyBackgroundAudio();

        void Service.Shell.IBackgroundPresenter.SetPaused(bool paused) => SetBackgroundPaused(paused);

        void Service.Shell.IBackgroundPresenter.ReportFailure(string message) => ReportBackgroundFailure(message);

        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || IsInteractiveTopBarElement(e.OriginalSource as DependencyObject))
                return;

            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }

            try { DragMove(); } catch { }
        }

        private static bool IsInteractiveTopBarElement(DependencyObject? source)
        {
            while (source != null)
            {
                if (source is ButtonBase or Selector or TextBoxBase or RangeBase)
                    return true;
                source = VisualTreeHelper.GetParent(source);
            }
            return false;
        }

        public void NavigateBack()
        {
            if (ViewModel.CurrentPage == null || _navigatingBack) return;
            _navigatingBack = true;
            var duration = TimeSpan.FromMilliseconds(250);
            var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var translate = new TranslateTransform();
            PageContent.RenderTransform = translate;
            PageContent.RenderTransformOrigin = new Point(0.5, 0.5);
            var pageFade = new DoubleAnimation(1, 0, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
            var slideOut = new DoubleAnimation(0, 80, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
            var overlayFade = new DoubleAnimation(1, 0, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
            pageFade.Completed += (s, e) =>
            {
                PageContent.Opacity = 1;
                PageContent.RenderTransform = null;
                PageOverlay.Opacity = 1;
                ViewModel.NavigateHome();
                ViewModel.RefreshNavVisibility();
                _navigatingBack = false;
            };
            PageContent.BeginAnimation(UIElement.OpacityProperty, pageFade);
            translate.BeginAnimation(TranslateTransform.XProperty, slideOut);
            PageOverlay.BeginAnimation(UIElement.OpacityProperty, overlayFade);
        }

        // ==================== Gamepad navigation (B6-04) ====================

        /// <summary>
        /// Moves keyboard focus or activates the focused control for the
        /// controller. Only the launcher's own focus is touched; no input is
        /// synthesized into other applications.
        /// </summary>
        public void HandleGamepadNavigation(Service.Runtime.Gamepad.GamepadUiAction action)
        {
            if (!IsVisible) return;
            // The controller is polled on a timer thread, so focus work must be
            // marshalled back to the window's dispatcher.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => HandleGamepadNavigation(action)));
                return;
            }
            try
            {
                switch (action)
                {
                    case Service.Runtime.Gamepad.GamepadUiAction.Up:
                        MoveFocusChecked(FocusNavigationDirection.Up);
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Down:
                        MoveFocusChecked(FocusNavigationDirection.Down);
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Left:
                        MoveFocusChecked(FocusNavigationDirection.Left);
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Right:
                        MoveFocusChecked(FocusNavigationDirection.Right);
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Confirm:
                        ConfirmFocusedElement();
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Back:
                        NavigateBack();
                        break;
                    case Service.Runtime.Gamepad.GamepadUiAction.Menu:
                        ViewModel.NavigateHome();
                        ViewModel.RefreshNavVisibility();
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Gamepad navigation failed: {ex.Message}", "Gamepad");
            }
        }

        private void MoveFocusChecked(FocusNavigationDirection direction)
        {
            if (Keyboard.FocusedElement is null)
            {
                MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                return;
            }
            MoveFocus(new TraversalRequest(direction));
        }

        private void ConfirmFocusedElement()
        {
            if (Keyboard.FocusedElement is UIElement element)
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(element);
                if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
                {
                    invoke.Invoke();
                    return;
                }
                if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider item)
                {
                    item.Select();
                    return;
                }
            }
            MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }

        // ==================== Background: colour, video state (B7-02) ====================

        private static IReadOnlyList<string?> _activeBackgroundFiles = Array.Empty<string?>();

        /// <summary>Files the window is currently showing; used to protect in-use cache entries.</summary>
        public static IReadOnlyList<string?> ActiveBackgroundFiles => _activeBackgroundFiles;

        /// <summary>Playback state mirrored from the actual player, exposed to the gallery page.</summary>
        public Service.Shell.BackgroundPlaybackState BackgroundPlayback { get; } = new();

        /// <summary>Applies the volume and mute state to whichever player is active.</summary>
        public void ApplyBackgroundAudio()
        {
            int volume = BackgroundPlayback.Volume;
            bool muted = BackgroundPlayback.IsMuted;
            try
            {
                BackgroundVideo.Volume = volume / 100.0;
                BackgroundVideo.IsMuted = muted;
            }
            catch { }
            try
            {
                if (_vlcPlayer is not null)
                {
                    _vlcPlayer.Volume = volume;
                    _vlcPlayer.Mute = muted;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("Volume could not be applied: " + ex.GetType().Name, "BG");
            }
        }

        public int SetBackgroundVolume(int volume)
        {
            int applied = BackgroundPlayback.SetVolume(volume);
            ApplyBackgroundAudio();
            return applied;
        }

        public bool SetBackgroundMuted(bool muted)
        {
            bool applied = BackgroundPlayback.SetMuted(muted);
            ApplyBackgroundAudio();
            return applied;
        }

        public void SetBackgroundPaused(bool paused)
        {
            if (paused) BackgroundPlayback.Pause();
            else BackgroundPlayback.Play();
            ApplyBackgroundResourcePolicy();
        }

        private sealed record BackgroundVideoRequest(string Video, string? Overlay, string? Poster, string? Original);
        private BackgroundVideoRequest? _requestedVideo;
        private BackgroundVideoRequest? _deferredVideo;
        private bool BackgroundIsSuspended => Service.Runtime.ResourceWork.IsPaused || !IsVisible || WindowState == WindowState.Minimized;
        private bool BackgroundShouldPause => BackgroundIsSuspended || !BackgroundPlayback.IsPlaying;

        internal void ApplyBackgroundResourcePolicy()
        {
            BackgroundPlayback.SetResourceSuspended(Service.Runtime.ResourceWork.IsPaused);
            if (!BackgroundShouldPause && _deferredVideo is { } pending)
            {
                _deferredVideo = null;
                _requestedVideo = null;
                SetBackgroundVideo(pending.Video, pending.Overlay, pending.Poster, pending.Original);
                return;
            }
            bool paused = BackgroundShouldPause;
            try
            {
                if (paused) BackgroundVideo.Pause();
                else if (BackgroundVideo.Source is not null) BackgroundVideo.Play();
            }
            catch { }
            try { _vlcPlayer?.SetPause(paused); }
            catch (Exception ex) { Logger.Debug("Pause could not be applied: " + ex.GetType().Name, "BG"); }
        }

        /// <summary>A failed player must not leave the window empty; the caller applies the fallback image.</summary>
        public void ReportBackgroundFailure(string message)
        {
            BackgroundPlayback.ReportDeviceError(message);
            Logger.Warn(message, "BG");
        }

        private static void SetActiveBackgroundFiles(params string?[] files)
            => _activeBackgroundFiles = files.Where(x => !string.IsNullOrEmpty(x)).ToArray();

        // ==================== Background: Static Image ====================

        public void SetBackgroundImage(string filePath)
        {
            _deferredVideo = null;
            var requestId = Interlocked.Increment(ref _backgroundRequestId);
            try
            {
                StopVideoPlayback();
                BackgroundPlayback.DetachVideo();
                SetActiveBackgroundFiles(filePath);
                RestoreRootBackground();
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    _ = SetBackgroundImageAsync(filePath, requestId);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to set background image: " + ex.Message, "BG");
                SetBackgroundResource("pack://application:,,,/Images/FluentHero.jpg");
            }
        }

        private async Task SetBackgroundImageAsync(string filePath, long requestId, bool useDefaultOnFailure = true)
        {
            try
            {
                BitmapSource? bitmap = await Task.Run(() => WebPHelper.LoadImage(filePath));
                if (requestId != Volatile.Read(ref _backgroundRequestId)) return;

                if (bitmap != null)
                {
                    BackgroundImage.Source = bitmap;
                    if (BackgroundVideo.Opacity == 0 && VideoFrameImage.Opacity == 0)
                        BackgroundImage.Opacity = 1;
                    Logger.Debug("BackgroundImage set OK (" + bitmap.PixelWidth + "x" + bitmap.PixelHeight + ")", "BG");
                }
                else
                {
                    Logger.Warn("WebPHelper returned null for: " + filePath + ", using default", "BG");
                    if (useDefaultOnFailure) SetBackgroundResource("pack://application:,,,/Images/FluentHero.jpg");
                }
            }
            catch (Exception ex)
            {
                if (requestId == Volatile.Read(ref _backgroundRequestId))
                {
                    Logger.Warn("Failed to load background image: " + ex.Message, "BG");
                    if (useDefaultOnFailure) SetBackgroundResource("pack://application:,,,/Images/FluentHero.jpg");
                }
            }
        }

        public void SetBackgroundResource(string uriString)
        {
            _deferredVideo = null;
            Interlocked.Increment(ref _backgroundRequestId);
            try
            {
                StopVideoPlayback();
                BackgroundPlayback.DetachVideo();
                SetActiveBackgroundFiles(uriString);
                RestoreRootBackground();
                BackgroundImage.Source = new BitmapImage(new Uri(uriString, UriKind.RelativeOrAbsolute));
                BackgroundImage.Opacity = 1;
            }
            catch { }
        }

        public void SetBackgroundVideo(string videoPath, string? overlayImagePath = null, string? fallbackImagePath = null,
            string? originalVideoPath = null)
        {
            var request = new BackgroundVideoRequest(videoPath, overlayImagePath, fallbackImagePath, originalVideoPath);
            if (_requestedVideo == request && BackgroundPlayback.HasVideo && !BackgroundPlayback.UsedFallback) return;

            long requestId = Interlocked.Increment(ref _backgroundRequestId);
            try
            {
                StopVideoPlayback();
                if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
                {
                    BackgroundPlayback.DetachVideo();
                    SetActiveBackgroundFiles();
                    if (!string.IsNullOrEmpty(fallbackImagePath)) SetBackgroundImage(fallbackImagePath);
                    return;
                }
                _requestedVideo = request;
                SetActiveBackgroundFiles(videoPath, overlayImagePath, fallbackImagePath, originalVideoPath);
                BackgroundPlayback.SetResourceSuspended(Service.Runtime.ResourceWork.IsPaused);
                BackgroundPlayback.AttachVideo(videoPath);
                if (!string.IsNullOrEmpty(fallbackImagePath))
                    _ = SetBackgroundImageAsync(fallbackImagePath, requestId, useDefaultOnFailure: false);
                if (BackgroundIsSuspended)
                {
                    _deferredVideo = request;
                    return;
                }
                ApplyBackgroundAudio();
                _videoFallbackPath = fallbackImagePath;
                _lastVideoPath = videoPath;
                _videoUsingMediaElement = false;
                _mediaElementFailed = false;

                // Load theme overlay (WebP) on top of video
                if (!string.IsNullOrEmpty(overlayImagePath) && File.Exists(overlayImagePath))
                {
                    _ = LoadVideoOverlayAsync(overlayImagePath, requestId);
                }

                var ext = Path.GetExtension(videoPath).ToLowerInvariant();
                if (ext == ".webm")
                {
                    Logger.Debug("Using in-window VLC background for " + ext + ": " + videoPath, "BG");
                    _ = PlayVlcBackgroundAsync(videoPath, fallbackImagePath);
                    return;
                }

                RestoreRootBackground();
                _videoUsingMediaElement = true;
                Logger.Debug("Opening video through MediaElement: " + videoPath, "BG");
                BackgroundVideo.Source = new Uri(videoPath, UriKind.Absolute);
                BackgroundVideo.Play();

                // If MediaElement fails, MediaElement_Failed will trigger VLC fallback
            }
            catch (Exception ex)
            {
                Logger.Warn("SetBackgroundVideo exception: " + ex.Message, "BG");
                _ = PlayVlcBackgroundAsync(originalVideoPath ?? videoPath, fallbackImagePath);
            }
        }

        private async Task LoadVideoOverlayAsync(string path, long requestId)
        {
            try
            {
                var overlay = await Task.Run(() => WebPHelper.LoadImage(path));
                if (overlay is null || requestId != Volatile.Read(ref _backgroundRequestId)) return;
                VideoOverlayImage.Source = overlay;
                VideoOverlayImage.Opacity = 1;
            }
            catch (Exception ex) { Logger.Debug($"Video overlay unavailable: {ex.GetType().Name}", "BG"); }
        }

        // ==================== Background: Video (LibVLCSharp software rendering) ====================

        private LibVLC? _libVLC;
        private Task<LibVLC>? _vlcInitialization;
        private LibVLCSharp.Shared.MediaPlayer? _vlcPlayer;
        private Task _vlcShutdown = Task.CompletedTask;
        private string? _videoFallbackPath;
        private WriteableBitmap? _videoBitmap;
        private long _backgroundRequestId;
        private readonly object _vlcBufferLock = new();
        private readonly List<IntPtr> _retiredVlcBuffers = new();
        private IntPtr _vlcWriteBuffer;
        private IntPtr _vlcReadyBuffer;
        private int _vlcBufferSize;
        private int _vlcFrameStride;
        private int _vlcFrameWidth;
        private int _vlcFrameHeight;
        private int _vlcFrameUpdatePending;

        private Task<LibVLC> GetOrCreateLibVlcAsync() =>
            _vlcInitialization ??= Task.Run(() =>
            {
                var libVlc = new LibVLC("--no-video-title-show", "--quiet", "--no-stats", "--avcodec-hw=any",
                    "--drop-late-frames", "--skip-frames");
                Logger.Debug("LibVLC initialized: " + libVlc.Version, "BG");
                return libVlc;
            });

        private async Task DisposeVlcAsync()
        {
            await _vlcShutdown.ConfigureAwait(false);
            try
            {
                if (_vlcInitialization != null)
                    (await _vlcInitialization.ConfigureAwait(false)).Dispose();
            }
            catch (Exception ex) { Logger.Debug("LibVLC disposal: " + ex.Message, "BG"); }
        }

        private bool _videoUsingMediaElement;
        private bool _mediaElementFailed;

        private void StopVideoPlayback(bool detachState = true)
        {
            try
            {
                _requestedVideo = null;
                _deferredVideo = null;
                _videoUsingMediaElement = false;
                _mediaElementFailed = false;

                // Stop MediaElement (safe, UI thread)
                try { BackgroundVideo.Stop(); } catch { }
                BackgroundVideo.Source = null;
                BackgroundVideo.Opacity = 0;

                // Stop VLC: signal callbacks to skip before disposing the player.
                var player = _vlcPlayer;
                if (player != null)
                {
                    _vlcStopping = true;
                    _vlcPlayer = null;
                    player.EndReached -= VlcPlayer_EndReached;
                    player.EncounteredError -= VlcPlayer_Error;
                    // Dispose on background thread to avoid deadlock with VLC callbacks.
                    _vlcShutdown = Task.Run(() =>
                    {
                        try { player.Stop(); } catch { }
                        try { player.Dispose(); } catch { }
                        FreeVlcBuffers();
                    });
                }
                _videoBitmap = null;
                Interlocked.Exchange(ref _vlcFrameUpdatePending, 0);
                VideoFrameImage.Source = null;
                VideoFrameImage.Opacity = 0;
                VideoOverlayImage.Opacity = 0;
                BackgroundImage.Opacity = 1;
                if (detachState) BackgroundPlayback.DetachVideo();
            }
            catch { }
        }

        private void RestoreRootBackground()
        {
            RootChrome.Background = TryFindResource("AppBackgroundBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x11, 0x12, 0x16));
        }

        private void MediaElement_Opened(object sender, RoutedEventArgs e)
        {
            if (!_videoUsingMediaElement) return;
            Logger.Debug("MediaElement opened: " +
                BackgroundVideo.NaturalVideoWidth + "x" + BackgroundVideo.NaturalVideoHeight, "BG");
            ApplyBackgroundResourcePolicy();
            BackgroundVideo.Opacity = 1;
            BackgroundImage.Opacity = 0;
            VideoFrameImage.Opacity = 0;
        }

        private void MediaElement_Ended(object sender, RoutedEventArgs e)
        {
            if (!_videoUsingMediaElement) return;
            BackgroundVideo.Position = TimeSpan.Zero;
            ApplyBackgroundResourcePolicy();
        }

        private void MediaElement_Failed(object sender, System.Windows.ExceptionRoutedEventArgs e)
        {
            if (!_videoUsingMediaElement || _mediaElementFailed) return;
            _mediaElementFailed = true;
            Logger.Warn("MediaElement could not open video; trying VLC: " + e.ErrorException?.Message, "BG");
            BackgroundVideo.Source = null;
            BackgroundVideo.Opacity = 0;
            BackgroundImage.Opacity = 1;
            _ = PlayVlcBackgroundAsync(_requestedVideo?.Original ?? _lastVideoPath ?? "", _videoFallbackPath);
        }

        private string? _lastVideoPath;

        private async Task PlayVlcBackgroundAsync(string videoPath, string? fallbackPath)
        {
            long requestId = Volatile.Read(ref _backgroundRequestId);
            try
            {
                await _vlcShutdown;
                if (requestId != Volatile.Read(ref _backgroundRequestId)) return;
                if (BackgroundIsSuspended)
                {
                    _deferredVideo = _requestedVideo;
                    return;
                }
                if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
                {
                    if (!string.IsNullOrEmpty(fallbackPath)) SetBackgroundImage(fallbackPath);
                    return;
                }
                var libVLC = await GetOrCreateLibVlcAsync();
                if (requestId != Volatile.Read(ref _backgroundRequestId)) return;
                if (BackgroundIsSuspended)
                {
                    _deferredVideo = _requestedVideo;
                    return;
                }

                RestoreRootBackground();
                BackgroundVideo.Source = null;
                BackgroundVideo.Opacity = 0;
                VideoFrameImage.Source = null;
                VideoFrameImage.Opacity = 0;

                _videoUsingMediaElement = false;
                _vlcStopping = false;
                Interlocked.Exchange(ref _vlcFrameUpdatePending, 0);
                _videoFallbackPath = fallbackPath;
                _lastVideoPath = videoPath;

                _libVLC = libVLC;
                var player = new LibVLCSharp.Shared.MediaPlayer(libVLC)
                {
                    Mute = BackgroundPlayback.IsMuted,
                    Volume = BackgroundPlayback.Volume,
                    EnableHardwareDecoding = true,
                };
                player.SetVideoFormatCallbacks((ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
                    ref uint pitches, ref uint lines) => VlcFormat(requestId, chroma, ref width, ref height, ref pitches, ref lines), null);
                player.SetVideoCallbacks(VlcLock, null, (_, _) => PresentVlcFrame(requestId));
                player.EndReached += VlcPlayer_EndReached;
                player.EncounteredError += VlcPlayer_Error;
                player.Playing += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(_vlcPlayer, player) && BackgroundShouldPause)
                        player.SetPause(true);
                }));
                _vlcPlayer = player;

                using var media = CreateVlcMedia(libVLC, videoPath);
                if (!player.Play(media)) throw new IOException("LibVLC could not start the background video.");
                Logger.Debug("VLC in-window background playback started", "BG");
            }
            catch (Exception ex)
            {
                if (requestId != Volatile.Read(ref _backgroundRequestId)) return;
                Logger.Warn("VLC in-window background failed: " + ex.Message, "BG");
                StopVideoPlayback(detachState: false);
                ReportBackgroundFailure("背景视频播放失败，已回退到静态背景。");
            }
        }

        private Media CreateVlcMedia(LibVLC libVLC, string videoPath)
        {
            var media = new Media(libVLC, new Uri(videoPath));
            media.AddOption(":no-video-title-show");
            media.AddOption(":avcodec-hw=any");
            media.AddOption(":drop-late-frames");
            media.AddOption(":skip-frames");
            media.AddOption(":input-repeat=65535");
            return media;
        }

        // VLC's memory output is the compatibility path. The display callback follows the video clock.
        private volatile bool _vlcStopping;

        private IntPtr VlcLock(IntPtr opaque, IntPtr planes)
        {
            lock (_vlcBufferLock)
            {
                unsafe { if (planes != IntPtr.Zero) ((IntPtr*)planes.ToPointer())[0] = _vlcWriteBuffer; }
            }
            return IntPtr.Zero;
        }

        private void PresentVlcFrame(long requestId)
        {
            if (_vlcStopping || requestId != Volatile.Read(ref _backgroundRequestId) || Service.Runtime.ResourceWork.IsPaused) return;
            if (Interlocked.Exchange(ref _vlcFrameUpdatePending, 1) == 1) return;
            lock (_vlcBufferLock)
            {
                (_vlcReadyBuffer, _vlcWriteBuffer) = (_vlcWriteBuffer, _vlcReadyBuffer);
            }

            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (requestId != Volatile.Read(ref _backgroundRequestId) || _vlcStopping || BackgroundShouldPause ||
                        _videoBitmap is not { } bitmap || !bitmap.TryLock(new Duration(TimeSpan.Zero))) return;
                    try
                    {
                        lock (_vlcBufferLock)
                        {
                            if (_vlcReadyBuffer == IntPtr.Zero || bitmap.PixelWidth != _vlcFrameWidth ||
                                bitmap.PixelHeight != _vlcFrameHeight) return;
                            CopyVlcFrame(bitmap);
                        }
                        bitmap.AddDirtyRect(new Int32Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight));
                    }
                    finally { bitmap.Unlock(); }

                    if (VideoFrameImage.Opacity == 0)
                    {
                        VideoFrameImage.Opacity = 1;
                        BackgroundImage.Opacity = 0;
                    }
                }
                catch { }
                finally
                {
                    if (requestId == Volatile.Read(ref _backgroundRequestId))
                        Interlocked.Exchange(ref _vlcFrameUpdatePending, 0);
                }
            }, System.Windows.Threading.DispatcherPriority.Render);
        }

        private unsafe void CopyVlcFrame(WriteableBitmap bitmap)
        {
            var source = (byte*)_vlcReadyBuffer;
            var destination = (byte*)bitmap.BackBuffer;
            int rowBytes = bitmap.PixelWidth * 4;
            int destinationStride = bitmap.BackBufferStride;
            if (_vlcFrameStride == destinationStride)
            {
                int bytes = _vlcFrameStride * bitmap.PixelHeight;
                Buffer.MemoryCopy(source, destination, bytes, bytes);
                return;
            }
            for (int row = 0; row < bitmap.PixelHeight; row++)
                Buffer.MemoryCopy(source + row * _vlcFrameStride, destination + row * destinationStride, destinationStride, rowBytes);
        }

        private uint VlcFormat(long requestId, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
        {
            if (_vlcStopping || requestId != Volatile.Read(ref _backgroundRequestId) || width == 0 || height == 0) return 0;
            try
            {
                unsafe
                {
                    byte* c = (byte*)chroma.ToPointer();
                    c[0] = (byte)'R'; c[1] = (byte)'V'; c[2] = (byte)'3'; c[3] = (byte)'2';
                }
                int w = checked((int)width), h = checked((int)height);
                int stride = checked(w * 4 + 31) & ~31;
                int rows = checked(h + 31) & ~31;
                pitches = (uint)stride;
                lines = (uint)rows;
                EnsureVlcFrameBuffers(w, h, stride, rows);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_vlcStopping || requestId != Volatile.Read(ref _backgroundRequestId)) return;
                    _videoBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    VideoFrameImage.Source = _videoBitmap;
                    VideoFrameImage.Opacity = 0;
                    BackgroundImage.Opacity = 1;
                }, System.Windows.Threading.DispatcherPriority.Render);

                Logger.Debug("VLC memory output: " + w + "x" + h, "BG");
                return 1;
            }
            catch (Exception ex)
            {
                Logger.Warn("VLC could not prepare the frame buffers: " + ex.Message, "BG");
                return 0;
            }
        }

        private unsafe void EnsureVlcFrameBuffers(int width, int height, int stride, int rows)
        {
            var required = checked(stride * rows);
            lock (_vlcBufferLock)
            {
                if (_vlcWriteBuffer == IntPtr.Zero || _vlcReadyBuffer == IntPtr.Zero || _vlcBufferSize < required)
                {
                    var write = NativeMemory.AlignedAlloc((nuint)required, 32);
                    void* ready;
                    try { ready = NativeMemory.AlignedAlloc((nuint)required, 32); }
                    catch { NativeMemory.AlignedFree(write); throw; }

                    if (_vlcWriteBuffer != IntPtr.Zero) _retiredVlcBuffers.Add(_vlcWriteBuffer);
                    if (_vlcReadyBuffer != IntPtr.Zero) _retiredVlcBuffers.Add(_vlcReadyBuffer);
                    _vlcWriteBuffer = (IntPtr)write;
                    _vlcReadyBuffer = (IntPtr)ready;
                    _vlcBufferSize = required;
                }

                _vlcFrameWidth = width;
                _vlcFrameHeight = height;
                _vlcFrameStride = stride;
            }
        }

        private unsafe void FreeVlcBuffers()
        {
            lock (_vlcBufferLock)
            {
                NativeMemory.AlignedFree(_vlcWriteBuffer.ToPointer());
                NativeMemory.AlignedFree(_vlcReadyBuffer.ToPointer());
                foreach (var buffer in _retiredVlcBuffers)
                    NativeMemory.AlignedFree(buffer.ToPointer());
                _retiredVlcBuffers.Clear();
                _vlcWriteBuffer = IntPtr.Zero;
                _vlcReadyBuffer = IntPtr.Zero;
                _vlcBufferSize = 0;
            }
        }

        private void VlcPlayer_EndReached(object? sender, EventArgs e)
        {
            // EndReached means current Media is finished; must create a new Media to replay
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (ReferenceEquals(_vlcPlayer, sender) && _vlcPlayer != null && _libVLC != null
                        && _lastVideoPath != null && !BackgroundShouldPause)
                    {
                        using var media = CreateVlcMedia(_libVLC, _lastVideoPath);
                        _vlcStopping = false;
                        _vlcPlayer.Play(media);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("VLC loop replay failed: " + ex.Message, "BG");
                }
            });
        }

        private void VlcPlayer_Error(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_vlcPlayer, sender)) return;
                StopVideoPlayback(detachState: false);
                ReportBackgroundFailure("背景视频播放失败（VLC），已回退到静态背景。");
            });
        }

    }
}
