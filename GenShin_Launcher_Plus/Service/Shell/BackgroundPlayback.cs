using System;
using System.Globalization;

namespace GenShin_Launcher_Plus.Service.Shell;

public sealed record BackgroundColorPalette(string Accent, string Light, string Dark);

/// <summary>
/// Derives the launcher palette from one accent colour. Shared by the application
/// startup path and the background gallery so both always produce the same
/// colours.
/// </summary>
public static class BackgroundColorTheme
{
    public const string DefaultAccent = "#60CDFF";

    public static BackgroundColorPalette FromAccent(string? hex, string fallback = DefaultAccent)
    {
        var color = Parse(hex) ?? Parse(fallback) ?? System.Windows.Media.Color.FromRgb(0x60, 0xCD, 0xFF);
        byte lighten(byte value) => (byte)Math.Min(255, value + 60);
        byte darken(byte value) => (byte)(value * 0.8);
        return new BackgroundColorPalette(
            ToHex(color),
            ToHex(System.Windows.Media.Color.FromRgb(lighten(color.R), lighten(color.G), lighten(color.B))),
            ToHex(System.Windows.Media.Color.FromRgb(darken(color.R), darken(color.G), darken(color.B))));
    }

    public static System.Windows.Media.Color? Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex.Trim()); }
        catch { return null; }
    }

    public static string ToHex(System.Windows.Media.Color color)
        => string.Create(CultureInfo.InvariantCulture, $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}");
}

/// <summary>What the window shows when video playback is not (or no longer) possible.</summary>
public enum BackgroundFallback
{
    Video,
    OverlayOnly,
    StaticImage,
    SolidColor,
}

public static class BackgroundFallbackPolicy
{
    /// <summary>
    /// A failed video must never leave an empty window: the overlay theme and the
    /// static poster are used in that order before falling back to a solid colour.
    /// </summary>
    public static BackgroundFallback Decide(bool videoFailed, bool hasVideoSource, bool hasOverlayImage, bool hasFallbackImage)
    {
        if (!videoFailed && hasVideoSource) return BackgroundFallback.Video;
        if (hasOverlayImage) return BackgroundFallback.OverlayOnly;
        if (hasFallbackImage) return BackgroundFallback.StaticImage;
        return BackgroundFallback.SolidColor;
    }
}

/// <summary>
/// Playback state of the (single) background video. Volume is clamped, mute and
/// pause are independent, and a device error stops playback while remembering why
/// so the UI can explain the fallback instead of going blank.
/// </summary>
public sealed class BackgroundPlaybackState
{
    public const int DefaultVolume = 60;

    private int _volume = DefaultVolume;
    private bool _isMuted = true;
    private bool _resourceSuspended;

    public bool HasVideo { get; private set; }
    public bool IsPlaying { get; private set; }

    /// <summary>Background video starts muted, matching the previous behaviour.</summary>
    public bool IsMuted => _isMuted;
    public int Volume => _volume;
    public string? Source { get; private set; }
    public string? LastError { get; private set; }
    public bool UsedFallback { get; private set; }

    public event EventHandler? Changed;

    public void AttachVideo(string? source, bool usedFallback = false, string? fallbackReason = null)
    {
        Source = source;
        HasVideo = !string.IsNullOrWhiteSpace(source);
        UsedFallback = usedFallback;
        LastError = usedFallback ? fallbackReason : null;
        IsPlaying = HasVideo;
        Raise();
    }

    public void DetachVideo()
    {
        Source = null;
        HasVideo = false;
        IsPlaying = false;
        UsedFallback = false;
        LastError = null;
        Raise();
    }

    public void Play()
    {
        if (!HasVideo) return;
        IsPlaying = true;
        LastError = null;
        Raise();
    }

    public void Pause()
    {
        if (!HasVideo) return;
        IsPlaying = false;
        Raise();
    }

    public void TogglePlayPause()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    internal void SetResourceSuspended(bool suspended)
    {
        if (_resourceSuspended == suspended) return;
        _resourceSuspended = suspended;
        Raise();
    }

    /// <summary>Sets the volume; out-of-range values are clamped, not rejected silently.</summary>
    public int SetVolume(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        if (clamped == _volume) return _volume;
        _volume = clamped;
        Raise();
        return _volume;
    }

    public bool SetMuted(bool muted)
    {
        if (_isMuted == muted) return _isMuted;
        _isMuted = muted;
        Raise();
        return _isMuted;
    }

    /// <summary>Playback failed (device lost, codec error); keeps the reason for the UI.</summary>
    public void ReportDeviceError(string message)
    {
        IsPlaying = false;
        UsedFallback = true;
        LastError = string.IsNullOrWhiteSpace(message) ? "背景视频播放失败，已回退到静态背景。" : message;
        Raise();
    }

    public string StatusText
    {
        get
        {
            if (!HasVideo) return "当前使用静态背景。";
            if (LastError is not null) return LastError;
            if (_resourceSuspended && IsPlaying) return "游戏运行中，背景视频已暂停。";
            string state = IsPlaying ? "播放中" : "已暂停";
            return IsMuted ? $"{state} · 已静音" : $"{state} · 音量 {_volume}%";
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
