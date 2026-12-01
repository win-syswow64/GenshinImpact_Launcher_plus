using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Runtime;

/// <summary>
/// Thread-safe list of the game instances the launcher knows about. It is kept
/// free of process and windowing APIs so the identity, foreground and exit rules
/// can be verified without starting a game.
/// </summary>
public sealed class RunningGameRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RunningGameInfo> _games = new(StringComparer.Ordinal);
    private string? _latestActiveKey;

    public event EventHandler<RunningGameInfo>? GameStarted;
    public event EventHandler<RunningGameInfo>? GameExited;

    public int Count { get { lock (_gate) return _games.Count; } }

    public IReadOnlyList<RunningGameInfo> All
    {
        get { lock (_gate) return _games.Values.ToArray(); }
    }

    public RunningGameInfo? LatestActive
    {
        get
        {
            lock (_gate)
            {
                if (_latestActiveKey != null && _games.TryGetValue(_latestActiveKey, out var tracked)) return tracked;
                return _games.Values.FirstOrDefault();
            }
        }
    }

    public bool Add(RunningGameInfo game)
    {
        bool added;
        lock (_gate)
        {
            if (_games.ContainsKey(game.IdentityKey)) return false;
            _games[game.IdentityKey] = game;
            _latestActiveKey = game.IdentityKey;
            added = true;
        }
        GameStarted?.Invoke(this, game);
        return added;
    }

    public bool Remove(string identityKey)
    {
        RunningGameInfo? removed;
        lock (_gate)
        {
            if (!_games.Remove(identityKey, out removed)) return false;
            if (string.Equals(_latestActiveKey, identityKey, StringComparison.Ordinal)) _latestActiveKey = null;
        }
        GameExited?.Invoke(this, removed);
        return true;
    }

    /// <summary>Removes every instance matching the predicate and reports how many were removed.</summary>
    public int RemoveWhere(Func<RunningGameInfo, bool> predicate)
    {
        List<RunningGameInfo> removed = new();
        lock (_gate)
        {
            foreach (string key in _games.Keys.ToArray())
            {
                if (!predicate(_games[key])) continue;
                removed.Add(_games[key]);
                _games.Remove(key);
                if (string.Equals(_latestActiveKey, key, StringComparison.Ordinal)) _latestActiveKey = null;
            }
        }
        foreach (var game in removed) GameExited?.Invoke(this, game);
        return removed.Count;
    }

    public void Clear() => RemoveWhere(_ => true);

    public RunningGameInfo? Find(string identityKey)
    {
        lock (_gate) return _games.TryGetValue(identityKey, out var game) ? game : null;
    }

    public RunningGameInfo? FindByProcessId(int processId)
    {
        lock (_gate) return _games.Values.FirstOrDefault(x => x.ProcessId == processId);
    }

    public RunningGameInfo? FindByGame(GameBiz biz)
    {
        lock (_gate) return _games.Values.FirstOrDefault(x => x.GameBiz.Value == biz.Value);
    }

    public bool IsRunning(GameBiz biz) => FindByGame(biz) != null;

    /// <summary>Marks the instance that currently owns the foreground window.</summary>
    public bool SetForeground(RunningGameInfo game)
    {
        lock (_gate)
        {
            if (!_games.ContainsKey(game.IdentityKey)) return false;
            _latestActiveKey = game.IdentityKey;
        }
        return true;
    }

    public bool SetForegroundByProcessId(int processId)
    {
        var game = FindByProcessId(processId);
        return game != null && SetForeground(game);
    }
}

public interface IRunningGameProcessSource
{
    /// <summary>Returns candidate processes for the known game executables.</summary>
    IReadOnlyList<Process> EnumerateGameProcesses();
}

public interface IForegroundWindowSource
{
    /// <summary>Process id that owns the foreground window, or 0.</summary>
    int GetForegroundProcessId();

    /// <summary>Window handle that currently has the foreground, or 0.</summary>
    nint GetForegroundWindowHandle();
}

internal sealed class SystemForegroundWindowSource : IForegroundWindowSource
{
    public int GetForegroundProcessId()
    {
        nint handle = GetForegroundWindow();
        if (handle == 0) return 0;
        _ = GetWindowThreadProcessId(handle, out uint processId);
        return (int)processId;
    }

    public nint GetForegroundWindowHandle() => GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);
}

internal sealed class SystemGameProcessSource : IRunningGameProcessSource
{
    public IReadOnlyList<Process> EnumerateGameProcesses()
    {
        var result = new List<Process>();
        foreach (string name in GameProcessIdentity.KnownExecutableNames())
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            result.AddRange(processes);
        }
        return result;
    }
}

/// <summary>
/// Discovers and tracks game instances, including games started outside the
/// launcher. Tracking is based on path + pid + start time; the service never
/// treats a same-named process in another directory as the same instance.
/// </summary>
public sealed class RunningGameService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly IRunningGameProcessSource _processSource;
    private readonly IForegroundWindowSource _foregroundSource;
    private readonly Func<GameBiz, string?> _resolveInstallPath;
    private readonly object _gate = new();
    private Timer? _timer;
    private int _polling;
    private bool _disposed;

    public RunningGameRegistry Registry { get; } = new();

    /// <summary>Raised when an external (not launcher-started) game becomes the active instance.</summary>
    public event EventHandler<RunningGameInfo>? ExternalGameDetected;

    public RunningGameService(
        Func<GameBiz, string?> resolveInstallPath,
        IRunningGameProcessSource? processSource = null,
        IForegroundWindowSource? foregroundSource = null)
    {
        _resolveInstallPath = resolveInstallPath ?? throw new ArgumentNullException(nameof(resolveInstallPath));
        _processSource = processSource ?? new SystemGameProcessSource();
        _foregroundSource = foregroundSource ?? new SystemForegroundWindowSource();
    }

    public RunningGameInfo? LatestActive => Registry.LatestActive;

    public bool IsGameRunning(GameBiz biz) => Registry.IsRunning(biz);

    /// <summary>Registers a game the launcher just started or discovered.</summary>
    public RunningGameInfo? Track(GameBiz biz, Process process)
    {
        var info = Describe(biz, process);
        if (info is null) return null;
        Registry.Add(info);
        return info;
    }

    /// <summary>Registers a process only when its executable identifies a known game.</summary>
    public RunningGameInfo? TrackIfKnownGame(Process process)
    {
        var (id, startTicks, path, name, exited) = DescribeProcess(process);
        if (exited || id == 0) return null;
        // An unresolved identity must never register an instance: an empty
        // GameBiz would otherwise show up as an unknown "game" in the overlay.
        if (GameProcessIdentity.ResolveGameBiz(path, name, _resolveInstallPath) is not { } biz
            || string.IsNullOrEmpty(biz.Value))
            return null;
        var info = new RunningGameInfo(biz.Value, id, name, startTicks, path, null)
        {
            WindowHandle = TryGetMainWindowHandle(process),
        };
        if (!Registry.Add(info)) return Registry.Find(info.IdentityKey);
        ExternalGameDetected?.Invoke(this, info);
        return info;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _timer != null) return;
            _timer = new Timer(_ => SafePoll(), null, TimeSpan.Zero, PollInterval);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>One polling round: drop exited instances, discover external games and refresh the active one.</summary>
    public void PollOnce()
    {
        DiscoverExternalGames();
        PruneExited();
        UpdateForeground();
    }

    public int PruneExited()
    {
        var known = Registry.All;
        if (known.Count == 0) return 0;
        var exitedKeys = new List<string>();
        foreach (var game in known)
        {
            if (HasExited(game)) exitedKeys.Add(game.IdentityKey);
        }
        int removed = 0;
        foreach (string key in exitedKeys)
        {
            if (Registry.Remove(key)) removed++;
        }
        return removed;
    }

    public int DiscoverExternalGames()
    {
        int before = Registry.Count;
        foreach (var process in _processSource.EnumerateGameProcesses())
        {
            try
            {
                TrackIfKnownGame(process);
            }
            catch (Exception ex)
            {
                Logger.Debug($"External game discovery skipped a process: {ex.GetType().Name}", "Runtime");
            }
            finally
            {
                process.Dispose();
            }
        }
        return Registry.Count - before;
    }

    public int UpdateForeground() => Registry.SetForegroundByProcessId(_foregroundSource.GetForegroundProcessId()) ? 1 : 0;

    public int ForegroundProcessId => _foregroundSource.GetForegroundProcessId();

    /// <summary>Describes a specific game instance without registering it.</summary>
    public RunningGameInfo? Describe(GameBiz biz, Process process)
    {
        var (id, startTicks, path, name, exited) = DescribeProcess(process);
        if (exited || id == 0) return null;
        return new RunningGameInfo(biz.Value, id, name, startTicks, path, null)
        {
            WindowHandle = TryGetMainWindowHandle(process),
        };
    }

    internal static (int ProcessId, long StartTimeUtcTicks, string? ExecutablePath, string ProcessName, bool HasExited) DescribeProcess(Process process)
    {
        int id = 0;
        string name = "";
        string? path = null;
        long ticks = 0;
        bool exited = false;
        try { id = process.Id; } catch { return (0, 0, null, "", true); }
        try { name = process.ProcessName; } catch { name = $"pid{id}"; }
        try { exited = process.HasExited; } catch { exited = false; }
        try
        {
            var start = process.StartTime.ToUniversalTime();
            ticks = start.Ticks;
        }
        catch
        {
            // Without access to the process start time the identity falls back to
            // pid + path; PID reuse is then reported instead of silently merged.
            ticks = 0;
        }
        try { path = process.MainModule?.FileName; } catch { path = null; }
        return (id, ticks, path, name, exited);
    }

    internal static bool HasExited(RunningGameInfo game)
    {
        try
        {
            using var process = Process.GetProcessById(game.ProcessId);
            if (process.HasExited) return true;
            if (!game.HasKnownStartTime) return false;
            try { return process.StartTime.ToUniversalTime().Ticks != game.StartTimeUtcTicks; }
            catch { return false; }
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static nint TryGetMainWindowHandle(Process process)
    {
        try
        {
            process.Refresh();
            return process.MainWindowHandle;
        }
        catch { return 0; }
    }

    private void SafePoll()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0) return;
        try { PollOnce(); }
        catch (Exception ex) { Logger.Warn($"Running game poll failed: {ex.Message}", "Runtime"); }
        finally { Volatile.Write(ref _polling, 0); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        Registry.Clear();
    }
}
