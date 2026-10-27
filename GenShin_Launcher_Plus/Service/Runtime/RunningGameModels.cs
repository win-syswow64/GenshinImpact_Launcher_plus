using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Runtime;

/// <summary>
/// A rectangle in virtual-screen coordinates. The overlay layout and its tests
/// operate on these values so multi-monitor placement never has to call user32.
/// </summary>
public readonly record struct ScreenBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsValid => Width > 0 && Height > 0;

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    /// <summary>Clamps a rectangle so it stays fully inside this display.</summary>
    public ScreenBounds ClampInside(int x, int y, int width, int height)
    {
        int clampedWidth = Math.Clamp(width, 1, Width);
        int clampedHeight = Math.Clamp(height, 1, Height);
        int clampedX = Math.Clamp(x, X, Right - clampedWidth);
        int clampedY = Math.Clamp(y, Y, Bottom - clampedHeight);
        return new ScreenBounds(clampedX, clampedY, clampedWidth, clampedHeight);
    }
}

public readonly record struct OverlayPlacement(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>
/// Places the overlay over a game's client area. The overlay must never cover
/// another monitor's content or a window that is mostly off-screen, so the
/// placement is resolved against the real display list instead of the primary
/// screen size.
/// </summary>
public static class OverlayLayout
{
    public const int MinWidth = 320;
    public const int MinHeight = 200;

    public static bool TryPlace(
        int clientX,
        int clientY,
        int clientWidth,
        int clientHeight,
        IReadOnlyList<ScreenBounds> screens,
        out OverlayPlacement placement,
        int minWidth = MinWidth,
        int minHeight = MinHeight)
    {
        placement = default;
        if (clientWidth <= 0 || clientHeight <= 0 || screens is null || screens.Count == 0) return false;

        int centerX = clientX + clientWidth / 2;
        int centerY = clientY + clientHeight / 2;
        var target = FindByCenter(screens, centerX, centerY) ?? FindByIntersection(screens, clientX, clientY, clientWidth, clientHeight);
        if (target is not { } screen || !screen.IsValid) return false;

        // Intersect the game area with the owning display, then keep a usable
        // minimum size so a very small or partly off-screen window still gets a
        // visible overlay.
        int left = Math.Max(clientX, screen.X);
        int top = Math.Max(clientY, screen.Y);
        int right = Math.Min(clientX + clientWidth, screen.Right);
        int bottom = Math.Min(clientY + clientHeight, screen.Bottom);
        int width = Math.Max(right - left, Math.Clamp(minWidth, 1, screen.Width));
        int height = Math.Max(bottom - top, Math.Clamp(minHeight, 1, screen.Height));

        var clamped = screen.ClampInside(left, top, width, height);
        placement = new OverlayPlacement(clamped.X, clamped.Y, clamped.Width, clamped.Height);
        return true;
    }

    private static ScreenBounds? FindByCenter(IReadOnlyList<ScreenBounds> screens, int x, int y)
        => screens.Where(s => s.IsValid && s.Contains(x, y))
                  .Cast<ScreenBounds?>()
                  .FirstOrDefault();

    private static ScreenBounds? FindByIntersection(IReadOnlyList<ScreenBounds> screens, int x, int y, int width, int height)
    {
        ScreenBounds? best = null;
        long bestArea = 0;
        foreach (var screen in screens)
        {
            if (!screen.IsValid) continue;
            int overlapWidth = Math.Min(x + width, screen.Right) - Math.Max(x, screen.X);
            int overlapHeight = Math.Min(y + height, screen.Bottom) - Math.Max(y, screen.Y);
            if (overlapWidth <= 0 || overlapHeight <= 0) continue;
            long area = (long)overlapWidth * overlapHeight;
            if (area > bestArea) { bestArea = area; best = screen; }
        }
        return best;
    }
}

/// <summary>
/// Identity of one running game instance. A recycled process id or a second
/// client with the same file name in another directory must never be mistaken
/// for the instance that was already registered, so the identity combines the
/// process id, the process start time and the executable path.
/// </summary>
public sealed record RunningGameInfo(
    GameBiz GameBiz,
    int ProcessId,
    string ProcessName,
    long StartTimeUtcTicks,
    string? ExecutablePath,
    string? WindowTitle)
{
    public string IdentityKey => BuildIdentityKey(ProcessId, StartTimeUtcTicks, ExecutablePath);

    /// <summary>Handle captured when the game was registered; may become stale.</summary>
    public nint WindowHandle { get; init; }

    public string DisplayName
    {
        get
        {
            var profile = GameProfiles.FindById(GameBiz.Game);
            return profile is null ? GameBiz.Value : $"{profile.DisplayName} · {GameBiz.Value}";
        }
    }

    public bool HasKnownStartTime => StartTimeUtcTicks > 0;

    public string DetailText => $"{ProcessName} ({ProcessId})";

    public static string BuildIdentityKey(int processId, long startTimeUtcTicks, string? executablePath)
        => $"{processId}|{startTimeUtcTicks}|{NormalizePathForComparison(executablePath) ?? ""}";

    /// <summary>
    /// Windows paths are case-insensitive; the identity key stores the folded
    /// form so the same file reported with different casing is one instance.
    /// </summary>
    public static string? NormalizePathForComparison(string? path)
        => NormalizePath(path)?.ToLowerInvariant();

    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch { return null; }
    }

    public static bool PathsEqual(string? left, string? right)
    {
        var a = NormalizePath(left);
        var b = NormalizePath(right);
        return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Maps an executable to a GameBiz without guessing. Clients that share one
/// executable name (星铁/绝区零/崩坏 3 的国际服与国服，以及 B 服) can only be
/// told apart by an explicitly registered installation directory.
/// </summary>
public static class GameProcessIdentity
{
    public static GameBiz? ResolveGameBiz(
        string? executablePath,
        string? processName,
        Func<GameBiz, string?>? resolveInstallPath = null)
    {
        var candidates = GetCandidateBizValues(executablePath, processName);
        if (candidates.Count == 0) return null;

        // A registered installation directory is the only evidence that can tell
        // clients sharing one executable name apart.
        string? directory = TryGetDirectory(executablePath);
        if (directory is not null && resolveInstallPath is not null)
        {
            foreach (var biz in candidates)
            {
                if (RunningGameInfo.PathsEqual(resolveInstallPath(biz), directory)) return biz;
            }
        }

        // Without registered evidence only an unambiguous file name may be
        // attributed; a shared name stays unknown instead of guessing a server.
        //
        // This must stay an early return.  GameBiz defines an implicit conversion
        // from string, so `cond ? candidates[0] : null` would let the null literal
        // convert to an EMPTY GameBiz and whose Nullable wrapper then reports
        // HasValue == true - an unresolved lookup would look like a resolved one.
        if (candidates.Count != 1) return null;
        return candidates[0];
    }

    /// <summary>
    /// Every GameBiz whose client uses this executable name. More than one entry
    /// means the name alone cannot identify a server. De-duplication compares the
    /// GameBiz value as a string so the result never depends on the record
    /// struct's equality semantics.
    /// </summary>
    public static IReadOnlyList<GameBiz> GetCandidateBizValues(string? executablePath, string? processName)
    {
        string? fileName = GetNormalizedExecutableName(executablePath, processName);
        if (fileName is null) return Array.Empty<GameBiz>();
        var candidates = new List<GameBiz>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in GameProfiles.All)
        {
            foreach (var biz in profile.GetSupportedServers())
            {
                if (!string.Equals(profile.GetExeName(biz), fileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(biz.Value)) continue;
                candidates.Add(biz);
            }
        }
        return candidates;
    }

    /// <summary>True when the executable belongs to at least one known game client.</summary>
    public static bool IsKnownGameExecutable(string? executablePath, string? processName)
        => GetCandidateBizValues(executablePath, processName).Count > 0;

    public static string? GetNormalizedExecutableName(string? executablePath, string? processName)
    {
        string fileName = !string.IsNullOrWhiteSpace(executablePath)
            ? Path.GetFileName(executablePath!)
            : processName ?? "";
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName : fileName + ".exe";
    }

    public static IReadOnlyList<string> KnownExecutableNames()
        => GameProfiles.All
            .SelectMany(x => new[] { x.CnExeName, x.GlobalExeName })
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x => Path.GetFileNameWithoutExtension(x))
            .ToList();

    private static string? TryGetDirectory(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        try { return Path.GetDirectoryName(Path.GetFullPath(executablePath!)); }
        catch { return null; }
    }
}
