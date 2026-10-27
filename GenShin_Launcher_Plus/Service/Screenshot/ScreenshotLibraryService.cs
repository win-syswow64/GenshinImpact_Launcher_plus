using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Screenshot;

public enum ScreenshotLibraryChangeKind
{
    Created,
    Changed,
    Deleted,
    Renamed,
    Overflowed,
}

public sealed class ScreenshotLibraryChangedEventArgs : EventArgs
{
    public ScreenshotLibraryChangeKind Kind { get; }
    public string? Path { get; }
    public Exception? Error { get; }

    public ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind kind, string? path = null, Exception? error = null)
    {
        Kind = kind;
        Path = path;
        Error = error;
    }
}

/// <summary>
/// Performs bounded, cancellable library scans away from the UI thread and
/// owns one watcher per configured root. Watcher events are hints; callers
/// should rescan rather than mutate the visual collection on watcher threads.
/// </summary>
public sealed class ScreenshotLibraryService : IDisposable
{
    public const int MaxFilesPerScan = 20_000;
    public const int MaxDirectoriesPerScan = 10_000;

    private readonly object _watcherGate = new();
    private readonly List<FileSystemWatcher> _watchers = new();

    public event EventHandler<ScreenshotLibraryChangedEventArgs>? Changed;

    public async Task<IReadOnlyList<ScreenshotItem>> ScanAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default)
    {
        var normalizedRoots = roots
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(TryNormalize)
            .Where(x => x != null)
            .Select(x => x!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return await Task.Run(() =>
        {
            var items = new List<ScreenshotItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in normalizedRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var path in EnumerateFiles(root, cancellationToken))
                {
                    if (!ScreenshotImageService.IsSupportedPath(path) || !seen.Add(path)) continue;
                    try
                    {
                        items.Add(new ScreenshotItem(path));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            return (IReadOnlyList<ScreenshotItem>)items
                .OrderByDescending(x => x.SaveTime)
                .ThenBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    public void StartWatching(IEnumerable<string> roots)
    {
        lock (_watcherGate)
        {
            StopWatchingNoLock();
            foreach (var root in roots.Select(TryNormalize).Where(x => x != null).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    var watcher = new FileSystemWatcher(root)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        Filter = "*.*",
                        InternalBufferSize = 64 * 1024,
                        EnableRaisingEvents = true,
                    };
                    watcher.Created += OnCreated;
                    watcher.Changed += OnChanged;
                    watcher.Deleted += OnDeleted;
                    watcher.Renamed += OnRenamed;
                    watcher.Error += OnError;
                    _watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Overflowed, root, ex));
                }
            }
        }
    }

    public void StopWatching()
    {
        lock (_watcherGate) StopWatchingNoLock();
    }

    public void Dispose() => StopWatching();

    private void StopWatchingNoLock()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnCreated;
            watcher.Changed -= OnChanged;
            watcher.Deleted -= OnDeleted;
            watcher.Renamed -= OnRenamed;
            watcher.Error -= OnError;
            watcher.Dispose();
        }
        _watchers.Clear();
    }

    private void OnCreated(object sender, FileSystemEventArgs e)
    {
        if (ScreenshotImageService.IsSupportedPath(e.FullPath))
            Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Created, e.FullPath));
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (ScreenshotImageService.IsSupportedPath(e.FullPath))
            Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Changed, e.FullPath));
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        if (ScreenshotImageService.IsSupportedPath(e.FullPath))
            Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Deleted, e.FullPath));
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (ScreenshotImageService.IsSupportedPath(e.FullPath) || ScreenshotImageService.IsSupportedPath(e.OldFullPath))
            Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Renamed, e.FullPath));
    }

    private void OnError(object sender, ErrorEventArgs e)
        => Changed?.Invoke(this, new ScreenshotLibraryChangedEventArgs(ScreenshotLibraryChangeKind.Overflowed, error: e.GetException()));

    private static IEnumerable<string> EnumerateFiles(string root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root)) yield break;

        var directories = new Stack<string>();
        directories.Push(root);
        int directoryCount = 0;
        int fileCount = 0;
        while (directories.Count > 0 && directoryCount++ < MaxDirectoriesPerScan && fileCount < MaxFilesPerScan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = directories.Pop();
            string[] files;
            try { files = Directory.GetFiles(current); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++fileCount > MaxFilesPerScan) yield break;
                yield return file;
            }

            string[] children;
            try { children = Directory.GetDirectories(current); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        directories.Push(child);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch { return null; }
    }
}
