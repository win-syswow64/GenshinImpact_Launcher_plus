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
    public partial class MainWindow : Window, Service.Shell.IBackgroundPresenter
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

            Closed += (_, _) => StopVideoPlayback();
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
                SetBackgroundResource("pack://application:,,,/Images/MainBackground.jpg");
            }
        }

        private async Task SetBackgroundImageAsync(string filePath, long requestId)
        {
            try
            {
                BitmapSource? bitmap = await Task.Run(() => WebPHelper.LoadImage(filePath));
                if (requestId != Volatile.Read(ref _backgroundRequestId)) return;

                if (bitmap != null)
                {
                    BackgroundImage.Source = bitmap;
                    BackgroundImage.Opacity = 1;
                    Logger.Debug("BackgroundImage set OK (" + bitmap.PixelWidth + "x" + bitmap.PixelHeight + ")", "BG");
                }
                else
                {
                    Logger.Warn("WebPHelper returned null for: " + filePath + ", using default", "BG");
                    SetBackgroundResource("pack://application:,,,/Images/MainBackground.jpg");
                }
            }
            catch (Exception ex)
            {
                if (requestId == Volatile.Read(ref _backgroundRequestId))
                {
                    Logger.Warn("Failed to load background image: " + ex.Message, "BG");
                    SetBackgroundResource("pack://application:,,,/Images/MainBackground.jpg");
                }
            }
        }

        public void SetBackgroundResource(string uriString)
        {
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

        public void SetBackgroundVideo(string videoPath, string? overlayImagePath = null, string? fallbackImagePath = null)
        {
            Interlocked.Increment(ref _backgroundRequestId);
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
                SetActiveBackgroundFiles(videoPath, overlayImagePath, fallbackImagePath);
                BackgroundPlayback.AttachVideo(videoPath);
                ApplyBackgroundAudio();
                _videoFallbackPath = fallbackImagePath;
                _lastVideoPath = videoPath;
                _videoUsingMediaElement = false;
                _mediaElementFailed = false;

                // Load theme overlay (WebP) on top of video
                if (!string.IsNullOrEmpty(overlayImagePath) && File.Exists(overlayImagePath))
                {
                    var overlay = WebPHelper.LoadImage(overlayImagePath);
                    if (overlay != null)
                    {
                        VideoOverlayImage.Source = overlay;
                        VideoOverlayImage.Opacity = 1;
                    }
                }

                var ext = Path.GetExtension(videoPath).ToLowerInvariant();
                if (ext is ".webm" or ".mkv")
                {
                    Logger.Debug("Using in-window VLC background for " + ext + ": " + videoPath, "BG");
                    PlayVlcBackground(videoPath, fallbackImagePath);
                    return;
                }

                // Try WPF MediaElement first (GPU-accelerated via Media Foundation + DXVA2)
                RestoreRootBackground();
                BackgroundImage.Opacity = 0;
                _videoUsingMediaElement = true;
                Logger.Debug("Trying MediaElement (GPU): " + videoPath, "BG");
                BackgroundVideo.Source = new Uri(videoPath, UriKind.Absolute);
                BackgroundVideo.Play();
                BackgroundVideo.Opacity = 1;

                // If MediaElement fails, MediaElement_Failed will trigger VLC fallback
            }
            catch (Exception ex)
            {
                Logger.Warn("SetBackgroundVideo exception: " + ex.Message, "BG");
                FallbackToVlcOrStatic(videoPath, fallbackImagePath);
            }
        }

        // ==================== Background: Video (LibVLCSharp software rendering) ====================

        private LibVLC? _libVLC;
        private LibVLCSharp.Shared.MediaPlayer? _vlcPlayer;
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
        private long _lastVlcFrameTick;

        private LibVLC GetOrCreateLibVLC()
        {
            if (_libVLC == null)
            {
                _libVLC = new LibVLC("--no-video-title-show", "--quiet", "--no-stats", "--avcodec-hw=any", "--drop-late-frames", "--skip-frames", "--file-caching=1000");
                Logger.Debug("LibVLC initialized: " + _libVLC.Version, "BG");
            }
            return _libVLC;
        }

        private bool _videoUsingMediaElement;
        private bool _mediaElementFailed;

        private void StopVideoPlayback()
        {
            try
            {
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
                    Task.Run(() => { try { player.Stop(); } catch { } try { player.Dispose(); } catch { } });
                }
                try { _videoBitmap?.Unlock(); } catch { }
                _videoBitmap = null;
                _vlcFrameUpdatePending = 0;
                VideoFrameImage.Source = null;
                VideoFrameImage.Opacity = 0;
                VideoOverlayImage.Opacity = 0;
                BackgroundPlayback.DetachVideo();
            }
            catch { }
        }

        private void RestoreRootBackground()
        {
            RootChrome.Background = TryFindResource("AppBackgroundBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x11, 0x12, 0x16));
        }

        // MediaElement events (GPU path)
        private void MediaElement_Opened(object sender, RoutedEventArgs e)
        {
            if (!_videoUsingMediaElement) return;
            Logger.Debug("MediaElement opened OK (GPU): " +
                BackgroundVideo.NaturalVideoWidth + "x" + BackgroundVideo.NaturalVideoHeight, "BG");
            BackgroundVideo.Position = TimeSpan.Zero;
            BackgroundVideo.Play();
            BackgroundVideo.Opacity = 1;
            // Hide VLC layer in case it was showing
            VideoFrameImage.Opacity = 0;
        }

        private void MediaElement_Ended(object sender, RoutedEventArgs e)
        {
            if (!_videoUsingMediaElement) return;
            BackgroundVideo.Position = TimeSpan.Zero;
            BackgroundVideo.Play();
        }

        private void MediaElement_Failed(object sender, System.Windows.ExceptionRoutedEventArgs e)
        {
            if (!_videoUsingMediaElement || _mediaElementFailed) return;
            _mediaElementFailed = true;
            string ext = _lastVideoPath != null ? System.IO.Path.GetExtension(_lastVideoPath).ToLower() : "";
            if (ext is ".webm" or ".mkv")
                Logger.Debug("MediaElement does not support " + ext + ", using VLC", "BG");
            else
                ReportBackgroundFailure("背景视频通过 MediaElement 播放失败，已切换到其他播放方式：" + e.ErrorException?.Message);
            BackgroundVideo.Source = null;
            BackgroundVideo.Opacity = 0;
            FallbackToVlcOrStatic(_lastVideoPath ?? "", _videoFallbackPath);
        }

        private string? _lastVideoPath;

        private void FallbackToVlcOrStatic(string videoPath, string? fallbackPath)
        {
            Logger.Debug("Falling back to in-window VLC background", "BG");
            PlayVlcBackground(videoPath, fallbackPath);
        }

        private void PlayVlcBackground(string videoPath, string? fallbackPath)
        {
            try
            {
                if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
                {
                    if (!string.IsNullOrEmpty(fallbackPath)) SetBackgroundImage(fallbackPath);
                    return;
                }

                RestoreRootBackground();
                BackgroundImage.Opacity = 0;
                BackgroundVideo.Source = null;
                BackgroundVideo.Opacity = 0;
                VideoFrameImage.Source = null;
                VideoFrameImage.Opacity = 0;

                _videoUsingMediaElement = false;
                _vlcStopping = false;
                _lastVlcFrameTick = 0;
                Interlocked.Exchange(ref _vlcFrameUpdatePending, 0);
                _videoFallbackPath = fallbackPath;
                _lastVideoPath = videoPath;

                var libVLC = GetOrCreateLibVLC();
                var player = new LibVLCSharp.Shared.MediaPlayer(libVLC)
                {
                    Mute = BackgroundPlayback.IsMuted,
                    Volume = BackgroundPlayback.Volume,
                    EnableHardwareDecoding = true,
                };
                player.SetVideoFormatCallbacks(VlcFormat, VlcCleanup);
                player.SetVideoCallbacks(VlcLock, VlcUnlock, VlcDisplay);
                player.EndReached += VlcPlayer_EndReached;
                player.EncounteredError += VlcPlayer_Error;
                _vlcPlayer = player;

                using var media = CreateVlcMedia(libVLC, videoPath);
                player.Play(media);
                Logger.Debug("VLC in-window background playback started", "BG");
            }
            catch (Exception ex)
            {
                Logger.Warn("VLC in-window background failed: " + ex.Message, "BG");
                StopVideoPlayback();
                RestoreRootBackground();
                if (!string.IsNullOrEmpty(fallbackPath)) SetBackgroundImage(fallbackPath);
            }
        }

        private Media CreateVlcMedia(LibVLC libVLC, string videoPath)
        {
            var media = new Media(libVLC, new Uri(videoPath));
            media.AddOption(":no-video-title-show");
            media.AddOption(":avcodec-hw=any");
            media.AddOption(":file-caching=1000");
            media.AddOption(":drop-late-frames");
            media.AddOption(":skip-frames");
            media.AddOption(":no-audio");
            media.AddOption(":input-repeat=65535");
            return media;
        }

        // VLC video callbacks for software rendering (IntPtr-based delegates).
        // VLC writes into one unmanaged buffer while WPF copies the last completed frame from another.
        private volatile bool _vlcStopping;

        private IntPtr VlcLock(IntPtr opaque, IntPtr planes)
        {
            lock (_vlcBufferLock)
            {
                unsafe { if (planes != IntPtr.Zero) ((IntPtr*)planes.ToPointer())[0] = _vlcWriteBuffer; }
            }
            return IntPtr.Zero;
        }

        private void VlcUnlock(IntPtr opaque, IntPtr picture, IntPtr planes)
        {
            if (_vlcStopping) return;
            if (_videoBitmap == null || _vlcWriteBuffer == IntPtr.Zero) return;

            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastVlcFrameTick);
            if (now - last < 33) return;
            Interlocked.Exchange(ref _lastVlcFrameTick, now);

            if (Interlocked.Exchange(ref _vlcFrameUpdatePending, 1) == 1) return;
            lock (_vlcBufferLock)
            {
                (_vlcReadyBuffer, _vlcWriteBuffer) = (_vlcWriteBuffer, _vlcReadyBuffer);
            }

            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_vlcStopping || _videoBitmap == null) return;
                    lock (_vlcBufferLock)
                    {
                        if (_vlcReadyBuffer == IntPtr.Zero || _vlcBufferSize <= 0) return;
                        _videoBitmap.WritePixels(
                            new System.Windows.Int32Rect(0, 0, _vlcFrameWidth, _vlcFrameHeight),
                            _vlcReadyBuffer,
                            _vlcBufferSize,
                            _vlcFrameStride);
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _vlcFrameUpdatePending, 0); }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private void VlcDisplay(IntPtr opaque, IntPtr picture)
        {
            // Frame already committed in VlcUnlock
        }

        private void VlcCleanup(ref IntPtr opaque)
        {
            Interlocked.Exchange(ref _vlcFrameUpdatePending, 0);
        }

        private uint VlcFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
        {
            if (_vlcStopping) return 0;
            unsafe
            {
                byte* c = (byte*)chroma.ToPointer();
                c[0] = (byte)'R'; c[1] = (byte)'V'; c[2] = (byte)'3'; c[3] = (byte)'2';
            }
            pitches = width * 4;
            lines = height;

            int w = (int)width, h = (int)height;
            EnsureVlcFrameBuffers(w, h, (int)pitches);
            Dispatcher.Invoke(() =>
            {
                _videoBitmap = new WriteableBitmap(w, h, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null);
                VideoFrameImage.Source = _videoBitmap;
                VideoFrameImage.Opacity = 1;
            });

            Logger.Debug("VLC format: " + w + "x" + h + " BGRA", "BG");
            return 1;
        }

        private void EnsureVlcFrameBuffers(int width, int height, int stride)
        {
            var required = checked(stride * height);
            lock (_vlcBufferLock)
            {
                _vlcFrameWidth = width;
                _vlcFrameHeight = height;
                _vlcFrameStride = stride;
                if (_vlcWriteBuffer != IntPtr.Zero && _vlcReadyBuffer != IntPtr.Zero && _vlcBufferSize >= required)
                    return;

                if (_vlcWriteBuffer != IntPtr.Zero) _retiredVlcBuffers.Add(_vlcWriteBuffer);
                if (_vlcReadyBuffer != IntPtr.Zero) _retiredVlcBuffers.Add(_vlcReadyBuffer);

                _vlcWriteBuffer = Marshal.AllocHGlobal(required);
                _vlcReadyBuffer = Marshal.AllocHGlobal(required);
                _vlcBufferSize = required;
                unsafe
                {
                    new Span<byte>(_vlcWriteBuffer.ToPointer(), required).Clear();
                    new Span<byte>(_vlcReadyBuffer.ToPointer(), required).Clear();
                }
            }
        }

        private void FreeVlcBuffers()
        {
            lock (_vlcBufferLock)
            {
                if (_vlcWriteBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_vlcWriteBuffer);
                if (_vlcReadyBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_vlcReadyBuffer);
                foreach (var buffer in _retiredVlcBuffers)
                    if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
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
                    if (_vlcPlayer != null && _libVLC != null && _lastVideoPath != null)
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
            ReportBackgroundFailure("背景视频播放失败（VLC），已回退到静态背景。");
            Dispatcher.BeginInvoke(() => { StopVideoPlayback(); ShowFallbackImage(); });
        }

        private void ShowFallbackImage()
        {
            if (!string.IsNullOrEmpty(_videoFallbackPath) && File.Exists(_videoFallbackPath))
            {
                var bmp = WebPHelper.LoadImage(_videoFallbackPath);
                if (bmp != null) { BackgroundImage.Source = bmp; BackgroundImage.Opacity = 1; return; }
            }
            BackgroundImage.Opacity = 1;
        }

    }
}
