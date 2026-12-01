using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Detects game state by comparing local version with API versions.
/// </summary>
public static class GameStateService
{
    public static async Task<Version?> GetLocalVersionAsync(string gameBiz, string? installPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) return null;
        var configured = GetLocalVersion(installPath);
        if (configured != null) return configured;
        var profile = GameProfiles.FindById(new GameBiz(gameBiz).Game);
        if (profile == null) return null;
        var configuredExe = (await HoYoPlayApiService.GetGameConfigAsync(gameBiz, ct))?.ExeFileName;
        var exeName = string.IsNullOrWhiteSpace(configuredExe)
            ? profile.GetExeName(new GameBiz(gameBiz))
            : Path.GetFileName(configuredExe);
        if (string.IsNullOrWhiteSpace(exeName))
            exeName = profile.GetExeName(new GameBiz(gameBiz));
        var exe = Path.Combine(installPath, exeName);
        if (!File.Exists(exe)) return null;
        try
        {
            var info = await HoYoPlayApiService.GetGameScanInfoAsync(gameBiz, ct);
            if (info == null) return null;
            await using var file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(await Runtime.ResourceWork.HashAsync(file,
                System.Security.Cryptography.HashAlgorithmName.MD5, ct).ConfigureAwait(false));
            return GetFingerprintVersion(info, hash);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"Executable fingerprint unavailable: {ex.Message}", "GameState"); return null; }
    }

    internal static Version? GetFingerprintVersion(Models.HoYoPlay.GameScanInfo info, string hash)
    {
        var versions = info.Executables
            .Where(exe => string.Equals(exe.MD5, hash, StringComparison.OrdinalIgnoreCase))
            .Select(exe => Version.TryParse(exe.Version, out var version) ? version : null)
            .Where(version => version != null).Distinct().ToList();
        return versions.Count == 1 ? versions[0] : null;
    }
    /// <summary>
    /// Get the local game version from config.ini
    /// </summary>
    public static Version? GetLocalVersion(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return null;
        try
        {
            var configPath = Path.Combine(installPath, "config.ini");
            if (!File.Exists(configPath)) return null;
            var content = File.ReadAllText(configPath);
            var match = Regex.Match(content, @"game_version=(.+)");
            if (match.Success && Version.TryParse(match.Groups[1].Value.Trim(), out var ver))
                return ver;
        }
        catch (Exception ex)
        {
            Logger.Warn($"GetLocalVersion failed: {ex.Message}", "GameState");
        }
        return null;
    }

    /// <summary>
    /// Check if the game exe exists in the install path
    /// </summary>
    public static bool IsGameInstalled(
        string? installPath,
        GameProfile profile,
        GameBiz biz,
        bool trustExplicitPath = false)
    {
        if (string.IsNullOrEmpty(installPath) || !Directory.Exists(installPath))
            return false;
        var (installedGame, detectedServer) = GameSearchService.ReadInstalledIdentity(installPath);
        if ((installedGame != null && !string.Equals(installedGame, biz.Game, StringComparison.OrdinalIgnoreCase))
            || !biz.MatchesInstalledServer(detectedServer))
            return false;
        if (!trustExplicitPath && string.IsNullOrEmpty(detectedServer) &&
            (string.Equals(profile.CnExeName, profile.GlobalExeName, StringComparison.OrdinalIgnoreCase) || biz.IsBilibili()))
        {
            // A same-name executable cannot distinguish CN/global, and the
            // CN executable alone cannot distinguish official/Bilibili. A
            // matching per-biz HoYoPlay registry entry remains authoritative.
            var registered = GameSearchService.FindGame(profile, biz.Server);
            if (registered == null || !PathsEqual(installPath, registered.Path))
                return false;
        }
        var exe = GetConfiguredExecutableName(installPath) ?? profile.GetExeName(biz);
        return File.Exists(Path.Combine(installPath, exe));
    }

    public static string? GetConfiguredExecutableName(string installPath)
    {
        try
        {
            var configPath = Path.Combine(installPath, "config.ini");
            if (!File.Exists(configPath)) return null;
            foreach (var raw in File.ReadLines(configPath))
            {
                var index = raw.IndexOf('=');
                if (index <= 0 || !raw[..index].Trim().Equals("exe_file_name", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = raw[(index + 1)..].Trim().Trim('"');
                var name = Path.GetFileName(value);
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }
        }
        catch { }
        return null;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Detect the current state of a game
    /// </summary>
    public static Task<GameStateInfo> DetectGameStateAsync(DataModel data, string gameBiz, CancellationToken ct = default)
        => DetectGameStateAsync(gameBiz, data.GetExactGamePath(gameBiz), GetPredownloadAudioSelection(data, gameBiz), ct);

    internal static IReadOnlyCollection<string>? GetPredownloadAudioSelection(DataModel data, string gameBiz)
        => data.HasSelectedAudioLanguages(gameBiz) ? data.GetSelectedAudioLanguages(gameBiz) : null;

    /// <summary>Local status is available before any network requests, even on first launch.</summary>
    internal static GameStateInfo DetectLocalGameState(string gameBiz, string? installPath)
    {
        var info = new GameStateInfo { GameBiz = gameBiz, InstallPath = installPath ?? string.Empty };
        var profile = GameProfiles.FindById(new GameBiz(gameBiz).Game);
        if (profile == null)
        {
            info.State = GameState.NotInstalled;
            return info;
        }

        // Only the exact GameBiz path is valid here.  A legacy per-game
        // fallback can belong to a different server client.
        // This is the path stored explicitly for this GameBiz.  An older or
        // manually selected hard-link directory may not contain channel
        // metadata, so trust the mapping while still rejecting a positively
        // detected server mismatch and requiring the expected executable.
        info.IsInstalled = IsGameInstalled(
            installPath,
            profile,
            new GameBiz(gameBiz),
            trustExplicitPath: true);
        info.LocalVersion = info.IsInstalled ? GetLocalVersion(installPath) : null;
        info.State = info.IsInstalled ? GameState.Ready : GameState.NotInstalled;
        return info;
    }

    /// <summary>Enrich a fixed game/path snapshot without reading mutable launcher settings.</summary>
    public static Task<GameStateInfo> DetectGameStateAsync(string gameBiz, string? installPath, CancellationToken ct = default)
        => DetectGameStateAsync(gameBiz, installPath, null, ct);

    internal static async Task<GameStateInfo> DetectGameStateAsync(string gameBiz, string? installPath,
        IReadOnlyCollection<string>? selectedAudioLanguages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = DetectLocalGameState(gameBiz, installPath);
        if (GameProfiles.FindById(new GameBiz(gameBiz).Game) == null) return info;
        var release = HomeDataService.GetReleaseAsync(gameBiz, ct);
        if (!info.IsInstalled)
        {
            info.Availability = await HoYoPlayApiService.GetGameAvailabilityAsync(gameBiz, ct).ConfigureAwait(false);
            if (info.Availability?.IsReservationEnabled == true)
                info.State = GameState.ReservationAvailable;
            else if (info.Availability?.IsComingSoon == true)
                info.State = GameState.ComingSoon;
            else
                info.State = GameState.NotInstalled;
            // Still check for latest version
            var (latest, predownload) = await release.ConfigureAwait(false);
            info.LatestVersion = latest;
            info.PreDownloadVersion = predownload;
            return info;
        }

        if (info.LocalVersion == null)
            info.LocalVersion = await GetLocalVersionAsync(gameBiz, info.InstallPath, ct).ConfigureAwait(false);
        var (latestVer, predownloadVer) = await release.ConfigureAwait(false);
        info.LatestVersion = latestVer;
        info.PreDownloadVersion = predownloadVer;
        if (info.PreDownloadVersion != null && selectedAudioLanguages == null)
            selectedAudioLanguages = VoicePackageRecords.ReadInstalledLanguages(info.InstallPath, gameBiz);

        if (info.LocalVersion != null && info.LatestVersion != null)
        {
            if (Version.TryParse(info.LatestVersion, out var latest) &&
                info.LocalVersion < latest)
            {
                info.State = GameState.NeedUpdate;
            }
            else if (info.PreDownloadVersion != null)
            {
                info.State = HasPredownloadForHome(info.InstallPath, info.LocalVersion?.ToString(), info.PreDownloadVersion,
                    gameBiz, selectedAudioLanguages, ct)
                    ? GameState.Ready
                    : GameState.PreDownloadAvailable;
            }
            else
            {
                info.State = GameState.Ready;
            }
        }
        else if (info.PreDownloadVersion != null)
        {
            info.State = HasPredownloadForHome(info.InstallPath, info.LocalVersion?.ToString(), info.PreDownloadVersion,
                gameBiz, selectedAudioLanguages, ct)
                ? GameState.Ready
                : GameState.PreDownloadAvailable;
        }
        else
        {
            info.State = GameState.Ready;
        }

        Logger.Debug($"GameState: {gameBiz} state={info.State} local={info.LocalVersion} latest={info.LatestVersion} predownload={info.PreDownloadVersion}", "GameState");
        return info;
    }

    internal static bool HasPredownloadForHome(string installPath, string? localVersion, string predownloadVersion,
        string gameBiz, IReadOnlyCollection<string>? selectedAudioLanguages, CancellationToken ct)
    {
        if (PredownloadMarkerService.TryRead(installPath) is not { } marker)
            return HasLegacyPredownloadTag(installPath, localVersion, predownloadVersion, selectedAudioLanguages);
        if (marker.Schema != 1 || !string.Equals(marker.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(marker.TargetVersion, predownloadVersion, StringComparison.OrdinalIgnoreCase)
            || (localVersion != null && !string.Equals(marker.LocalVersion, localVersion, StringComparison.OrdinalIgnoreCase))
            || !string.Equals(GameInstallCoordinator.NormalizePath(marker.InstallPath),
                GameInstallCoordinator.NormalizePath(installPath), StringComparison.OrdinalIgnoreCase))
            return false;

        if (PredownloadMarkerService.NeedsSophonCacheMigration(marker) ||
            !CoversSelectedAudio(marker.Languages, selectedAudioLanguages)) return false;
        // The install worker revalidates checksums before reusing these files.
        return marker.Entries.Count > 0 && marker.Entries.All(entry =>
        {
            ct.ThrowIfCancellationRequested();
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RelativePath);
            var file = path == null ? null : new FileInfo(path);
            return file is { Exists: true } && file.Length == entry.Size;
        });
    }

    public static bool IsPreDownloadFinished(string installPath, string? localVersion, string? preDownloadVersion, string? gameBiz = null)
    {
        if (string.IsNullOrWhiteSpace(installPath) || string.IsNullOrWhiteSpace(preDownloadVersion))
            return false;

        try
        {
            if (!string.IsNullOrWhiteSpace(gameBiz) && PredownloadMarkerService.TryRead(installPath) != null)
            {
                return PredownloadMarkerService.IsCompleteAsync(
                    installPath, gameBiz, localVersion, preDownloadVersion, null)
                    .GetAwaiter().GetResult();
            }
            return HasLegacyPredownloadTag(installPath, localVersion, preDownloadVersion, null);
        }
        catch (Exception ex)
        {
            Logger.Warn($"IsPreDownloadFinished failed: {ex.Message}", "GameState");
            return false;
        }
    }
    private static bool HasLegacyPredownloadTag(string installPath, string? localVersion, string targetVersion,
        IReadOnlyCollection<string>? selectedAudioLanguages)
    {
        try
        {
            var configPath = Path.Combine(installPath, "config.ini");
            if (!File.Exists(configPath)) return false;

            var match = Regex.Match(File.ReadAllText(configPath), @"(?mi)^\s*predownload\s*=[ \t]*([^\r\n]+)");
            if (!match.Success) return false;

            var parts = match.Groups[1].Value.Split(',');
            return parts.Length >= 2
                && string.Equals(parts[1].Trim(), targetVersion, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(localVersion) || string.Equals(parts[0].Trim(), localVersion, StringComparison.OrdinalIgnoreCase))
                && CoversSelectedAudio(parts.Skip(2).SelectMany(value => value.Split('|', ';')), selectedAudioLanguages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug($"无法读取预下载标记：{ex.Message}", "GameState");
            return false;
        }
    }

    private static bool CoversSelectedAudio(IEnumerable<string>? available, IReadOnlyCollection<string>? selected)
    {
        if (selected is not { Count: > 0 }) return true;

        var cached = (available ?? []).OfType<string>().Select(VoicePackageRecords.NormalizeField)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return cached.IsSupersetOf(selected.OfType<string>().Select(VoicePackageRecords.NormalizeField).OfType<string>());
    }
}

public class GameStateInfo
{
    public string GameBiz { get; set; } = "";
    public GameState State { get; set; }
    public bool IsInstalled { get; set; }
    public string InstallPath { get; set; } = "";
    public Version? LocalVersion { get; set; }
    public string? LatestVersion { get; set; }
    public string? PreDownloadVersion { get; set; }
    public GameAvailabilityInfo? Availability { get; set; }
}

