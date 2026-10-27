using System;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service.Shell;

/// <summary>
/// What the background gallery needs from the main window. Keeping it an interface
/// means the gallery and its fixtures never reference a WPF window.
/// </summary>
public interface IBackgroundPresenter
{
    BackgroundPlaybackState Playback { get; }
    void ApplyImage(string? path);
    void ApplyVideo(string videoPath, string? overlayImagePath, string? fallbackImagePath);
    void ApplyResource(string uriString);
    void ApplyAudioState();
    void SetPaused(bool paused);
    void ReportFailure(string message);
}
