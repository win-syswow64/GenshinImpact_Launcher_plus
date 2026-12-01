using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Shell;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class BackgroundGalleryItemRow
{
    public BackgroundGalleryItemRow(BackgroundGalleryEntry entry) => Entry = entry;

    public BackgroundGalleryEntry Entry { get; }
    public string Label => Entry.Label;
    public string Url => Entry.ThumbnailUrl;
    public string KindText => Entry.IsVideo ? "视频" : "图片";
}

/// <summary>
/// Independent background browser: preview, apply, clear, colour and video
/// controls. It reuses the existing background service for caching and the main
/// window for playback, so there is only one background pipeline.
/// </summary>
public sealed class BackgroundGalleryPageViewModel : ObservableObject
{
    private readonly IBackgroundSource _source;
    private readonly IBackgroundPresenter _presenter;
    private readonly ToolboxSettingsService _toolbox;
    private readonly IShellPreferences _preferences;
    private readonly Func<GameProfile?> _activeProfile;
    private readonly Func<string> _activeGameBiz;
    private CancellationTokenSource? _operation;

    public BackgroundGalleryPageViewModel(
        IBackgroundSource source,
        IBackgroundPresenter presenter,
        ToolboxSettingsService toolbox,
        IShellPreferences preferences,
        Func<GameProfile?> activeProfile,
        Func<string> activeGameBiz)
    {
        _source = source;
        _presenter = presenter;
        _toolbox = toolbox;
        _preferences = preferences;
        _activeProfile = activeProfile;
        _activeGameBiz = activeGameBiz;

        _volume = toolbox.GetInt("background", ToolboxSettingsService.BackgroundVolumeKey,
            BackgroundPlaybackState.DefaultVolume, 0, 100);
        _isMuted = _toolbox.GetBool("background", ToolboxSettingsService.BackgroundMuteKey, true);
        _presenter.Playback.SetVolume(_volume);
        _presenter.Playback.SetMuted(_isMuted);
        _presenter.Playback.Changed += (_, _) => RefreshPlaybackState();

        _accentColorIndex = FindAccentColorIndex(preferences.AccentColor);
        RefreshPlaybackState();

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        ApplyCommand = new AsyncRelayCommand(ApplySelectedAsync);
        ClearCommand = new RelayCommand(ClearBackground);
        TogglePlayCommand = new RelayCommand(TogglePlay);
        ToggleMuteCommand = new RelayCommand(ToggleMute);
        ApplyAccentCommand = new RelayCommand(ApplyAccent);
    }

    public ObservableCollection<BackgroundGalleryItemRow> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    private ICommand? _backCommand;
    public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

    private int _selectedIndex = -1;
    public int SelectedIndex
    {
        get => _selectedIndex;
        set { if (SetProperty(ref _selectedIndex, value)) _ = PreviewSelectedAsync(); }
    }

    private string _previewStatus = "选择一个背景以预览。";
    public string PreviewStatus { get => _previewStatus; private set => SetProperty(ref _previewStatus, value); }

    private string? _previewPath;
    public string? PreviewPath { get => _previewPath; private set => SetProperty(ref _previewPath, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    public string PlaybackStatusText => _presenter.Playback.StatusText;
    public bool IsPlaying => _presenter.Playback.IsPlaying;

    private int _volume;
    public int Volume
    {
        get => _volume;
        set
        {
            int applied = _presenter.Playback.SetVolume(value);
            if (!SetProperty(ref _volume, applied)) return;
            _presenter.ApplyAudioState();
            _toolbox.SetParameter("background", ToolboxSettingsService.BackgroundVolumeKey, applied.ToString());
        }
    }

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            bool applied = _presenter.Playback.SetMuted(value);
            if (!SetProperty(ref _isMuted, applied)) return;
            _presenter.ApplyAudioState();
            _toolbox.SetParameter("background", ToolboxSettingsService.BackgroundMuteKey, applied.ToString());
        }
    }

    public IReadOnlyList<string> AccentColors { get; } = new[]
    {
        "#FF69B4", "#4B7BEC", "#A855F7", "#22C55E",
        "#F59E0B", "#EF4444", "#06B6D4", "#F472B6", "#60CDFF",
    };

    private int _accentColorIndex;
    public int AccentColorIndex { get => _accentColorIndex; set => SetProperty(ref _accentColorIndex, value); }

    public ICommand RefreshCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand TogglePlayCommand { get; }
    public ICommand ToggleMuteCommand { get; }
    public ICommand ApplyAccentCommand { get; }

    public void Cancel() => _operation?.Cancel();

    public async Task LoadAsync()
    {
        var profile = _activeProfile();
        if (profile is null)
        {
            StatusText = "没有可用的游戏配置。";
            return;
        }
        _operation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        StatusText = "正在获取背景列表…";
        try
        {
            var entries = await _source.LoadAsync(profile, _activeGameBiz(), cancellation.Token).ConfigureAwait(true);
            cancellation.Token.ThrowIfCancellationRequested();
            Items.Clear();
            foreach (var entry in entries) Items.Add(new BackgroundGalleryItemRow(entry));
            OnPropertyChanged(nameof(HasItems));
            StatusText = entries.Count == 0 ? "没有可用的背景，可使用自定义图片或视频。" : $"已加载 {entries.Count} 个背景。";
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消加载。";
        }
        catch (Exception ex)
        {
            StatusText = $"背景列表加载失败：{ex.Message}";
        }
        finally
        {
            cancellation.Dispose();
            if (ReferenceEquals(_operation, cancellation)) _operation = null;
        }
    }

    /// <summary>Caches the selected background locally, then hands it to the main window.</summary>
    public async Task ApplySelectedAsync()
    {
        if (SelectedIndex < 0 || SelectedIndex >= Items.Count)
        {
            StatusText = "请先选择一个背景。";
            return;
        }
        var entry = Items[SelectedIndex].Entry;
        var gameBiz = _activeGameBiz();
        var profile = _activeProfile();
        if (profile is null) return;

        try
        {
            string? url = entry.IsVideo ? (entry.VideoUrl ?? entry.ImageUrl) : (entry.ImageUrl ?? entry.ThumbnailUrl);
            if (string.IsNullOrWhiteSpace(url))
            {
                StatusText = "该背景没有可用的下载地址。";
                return;
            }
            StatusText = "正在缓存背景…";
            string? cached = await _source.CacheAsync(url!, profile.Id, CancellationToken.None).ConfigureAwait(true);
            if (string.IsNullOrEmpty(cached))
            {
                StatusText = "背景下载失败，已保留原有背景。";
                return;
            }

            if (entry.IsVideo)
            {
                string playback = await _source.PrepareVideoAsync(cached!, profile.Id, entry.VideoUrl, CancellationToken.None).ConfigureAwait(true);
                string? theme = string.IsNullOrWhiteSpace(entry.ThemeUrl)
                    ? null
                    : await _source.CacheAsync(entry.ThemeUrl!, profile.Id, CancellationToken.None).ConfigureAwait(true);
                string? fallback = string.IsNullOrWhiteSpace(entry.ImageUrl)
                    ? null
                    : await _source.CacheAsync(entry.ImageUrl!, profile.Id, CancellationToken.None).ConfigureAwait(true);
                if (_activeGameBiz() != gameBiz) return;
                _presenter.ApplyVideo(playback, theme, fallback);
            }
            else
            {
                if (_activeGameBiz() != gameBiz) return;
                _presenter.ApplyImage(cached);
            }

            GenShin_Launcher_Plus.Service.BackgroundService.CleanupUnusedBackgroundCache(profile.Id, new[] { cached });
            StatusText = $"已应用背景：{entry.Label}。";
            RefreshPlaybackState();
        }
        catch (Exception ex)
        {
            _presenter.ReportFailure($"背景应用失败：{ex.Message}");
            StatusText = $"背景应用失败：{ex.Message}";
        }
    }

    public void ApplyCustom(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _presenter.ApplyImage(path);
        _presenter.Playback.DetachVideo();
        StatusText = "已应用自定义背景。";
        RefreshPlaybackState();
    }

    public void ClearBackground()
    {
        _presenter.ApplyResource("pack://application:,,,/Images/FluentHero.jpg");
        StatusText = "已恢复默认背景。";
        RefreshPlaybackState();
    }

    public void TogglePlay()
    {
        _presenter.SetPaused(_presenter.Playback.IsPlaying);
        RefreshPlaybackState();
        StatusText = PlaybackStatusText;
    }

    public void ToggleMute() => IsMuted = !IsMuted;

    public void ApplyAccent()
    {
        if (AccentColorIndex < 0 || AccentColorIndex >= AccentColors.Count) return;
        string hex = AccentColors[AccentColorIndex];
        _preferences.ApplyAccent(hex);
        StatusText = $"已应用强调色 {hex}。";
    }

    public int FindAccentColorIndex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return 0;
        for (int i = 0; i < AccentColors.Count; i++)
            if (string.Equals(AccentColors[i], hex, StringComparison.OrdinalIgnoreCase)) return i;
        return 0;
    }

    public void ReportPreviewFailure(string message)
    {
        PreviewStatus = message;
        _presenter.ReportFailure(message);
    }

    private async Task PreviewSelectedAsync()
    {
        if (SelectedIndex < 0 || SelectedIndex >= Items.Count)
        {
            PreviewPath = null;
            PreviewStatus = "选择一个背景以预览。";
            return;
        }
        var entry = Items[SelectedIndex].Entry;
        var profile = _activeProfile();
        if (profile is null) return;
        try
        {
            PreviewStatus = "正在准备预览…";
            string url = entry.IsVideo ? (entry.ImageUrl ?? entry.ThumbnailUrl) : (entry.ImageUrl ?? entry.ThumbnailUrl);
            if (string.IsNullOrWhiteSpace(url))
            {
                PreviewStatus = $"{entry.Label}：没有可预览的图片，应用后可播放视频。";
                PreviewPath = null;
                return;
            }
            string? cached = await _source.CacheAsync(url, profile.Id, CancellationToken.None).ConfigureAwait(true);
            PreviewPath = cached;
            PreviewStatus = entry.IsVideo
                ? $"{entry.Label}（视频背景）：应用后由主窗口播放，可调音量、静音与暂停。"
                : $"{entry.Label}：可应用到主窗口。";
        }
        catch (Exception ex)
        {
            PreviewStatus = $"预览失败：{ex.Message}";
            PreviewPath = null;
        }
    }

    private void RefreshPlaybackState()
    {
        OnPropertyChanged(nameof(PlaybackStatusText));
        OnPropertyChanged(nameof(IsPlaying));
    }
}
