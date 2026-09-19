using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Library;

public sealed record PlaySession(string GameBiz, int ProcessId, DateTimeOffset Started, DateTimeOffset LastSeen, bool Completed)
{
    public double Minutes => Math.Max(0, (LastSeen - Started).TotalMinutes);
}

/// <summary>A separate, hidden launcher process checkpoints playtime after the main UI closes.</summary>
public sealed class PlayTimeService
{
    private readonly string _root;
    public PlayTimeService(string? root = null) => _root = root ?? Path.Combine(AtomicJsonFile.Root, "PlayTime");

    public static void StartTracker(GameBiz biz, Process game)
    {
        long ticks = game.StartTime.ToUniversalTime().Ticks;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = AppContext.BaseDirectory };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(PlayTimeService).Assembly.Location);
        start.ArgumentList.Add("--track-playtime");
        start.ArgumentList.Add(biz.Value);
        start.ArgumentList.Add(game.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(ticks.ToString(CultureInfo.InvariantCulture));
        using var tracker = Process.Start(start);
    }

    public async Task TrackAsync(GameBiz biz, int pid, long processStartTicks, CancellationToken ct = default)
    {
        if (!biz.IsKnown()) throw new ArgumentException("Unknown game.");
        using var game = Process.GetProcessById(pid);
        if (game.StartTime.ToUniversalTime().Ticks != processStartTicks) return; // PID may have been recycled.
        // File ownership spans asynchronous continuations and excludes duplicate trackers.
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, $"{biz.Value}-{pid}-{processStartTicks}.json");
        FileStream lease;
        try { lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; }
        using (lease)
        {
            var start = new DateTimeOffset(new DateTime(processStartTicks, DateTimeKind.Utc));
            var session = new PlaySession(biz.Value, pid, start, DateTimeOffset.UtcNow, false);
            Task exited = game.WaitForExitAsync(ct);
            while (!game.HasExited)
            {
                session = session with { LastSeen = DateTimeOffset.UtcNow };
                AtomicJsonFile.Write(path, session);
                await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(10), ct));
                ct.ThrowIfCancellationRequested();
            }
            session = session with { LastSeen = new DateTimeOffset(game.ExitTime.ToUniversalTime()), Completed = true };
            AtomicJsonFile.Write(path, session);
        }
    }

    public IReadOnlyList<PlaySession> Read()
    {
        if (!Directory.Exists(_root)) return Array.Empty<PlaySession>();
        return Directory.EnumerateFiles(_root, "*.json").Select(path =>
            JsonConvert.DeserializeObject<PlaySession>(AtomicJsonFile.Read(path)) ?? throw new InvalidDataException("游戏时长记录无效。"))
            .OrderByDescending(x => x.Started).ToList();
    }

    public static TimeSpan Between(IEnumerable<PlaySession> sessions, DateTimeOffset from, DateTimeOffset to)
    {
        // Merge overlapping sessions so two processes never double-count the same wall-clock time.
        var intervals = sessions.Select(x => (Start: x.Started > from ? x.Started : from, End: x.LastSeen < to ? x.LastSeen : to))
            .Where(x => x.End > x.Start).OrderBy(x => x.Start).ToList();
        TimeSpan total = TimeSpan.Zero;
        DateTimeOffset cursor = from;
        foreach (var interval in intervals)
        {
            var start = interval.Start > cursor ? interval.Start : cursor;
            if (interval.End > start) total += interval.End - start;
            if (interval.End > cursor) cursor = interval.End;
        }
        return total;
    }
}
