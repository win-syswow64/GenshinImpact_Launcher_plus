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
using Newtonsoft.Json.Linq;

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
        var result = new List<PlaySession>();
        foreach (string path in Directory.EnumerateFiles(_root, "*.json"))
        {
            var token = JToken.Parse(AtomicJsonFile.Read(path));
            // Export files may be selected inside this directory. They are a JSON
            // array (or a { sessions: [...] } wrapper), not tracker checkpoints.
            if (token.Type == JTokenType.Array || token["sessions"] is JArray) continue;
            var session = token.ToObject<PlaySession>() ?? throw new InvalidDataException("游戏时长记录无效。");
            result.Add(session);
        }
        return result.OrderByDescending(x => x.Started).ToList();
    }

    /// <summary>Imports the JSON export produced by the launcher or a small CSV file.</summary>
    public int ImportFrom(string path, string? defaultGameBiz = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("Playtime import file was not found.", path);
        return ImportSessions(ParseImport(File.ReadAllText(path), defaultGameBiz));
    }

    /// <summary>Adds validated sessions while keeping duplicate imports idempotent.</summary>
    public int ImportSessions(IEnumerable<PlaySession> sessions)
    {
        var incoming = sessions.ToList();
        foreach (var session in incoming) ValidateSession(session);
        var existing = Read().ToList();
        int added = 0;
        foreach (var session in incoming)
        {
            if (existing.Any(x => SameSession(x, session))) continue;
            Directory.CreateDirectory(_root);
            string path = Path.Combine(_root, $"{session.GameBiz}-manual-{Guid.NewGuid():N}.json");
            AtomicJsonFile.Write(path, session);
            existing.Add(session);
            added++;
        }
        return added;
    }

    /// <summary>Creates a completed manual session for historical correction.</summary>
    public int AddManualSession(GameBiz biz, DateTimeOffset started, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        if (duration > TimeSpan.FromDays(7)) throw new ArgumentOutOfRangeException(nameof(duration));
        return ImportSessions(new[]
        {
            new PlaySession(biz.Value, 0, started, started.Add(duration), true),
        });
    }

    public void ExportTo(string path, IEnumerable<PlaySession> sessions)
    {
        var list = sessions.ToList();
        foreach (var session in list) ValidateSession(session);
        AtomicJsonFile.Write(path, list);
    }

    public static IReadOnlyList<PlaySession> ParseImport(string text, string? defaultGameBiz = null)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Playtime import file is empty.");
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith("[", StringComparison.Ordinal) || trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                var token = JToken.Parse(text);
                var list = token is JArray array
                    ? array.ToObject<List<PlaySession>>()
                    : token["sessions"]?.ToObject<List<PlaySession>>() ??
                      new List<PlaySession> { token.ToObject<PlaySession>()! };
                if (list is null || list.Count == 0) throw new InvalidDataException("Playtime import contains no sessions.");
                return list;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Playtime JSON is invalid.", exception);
            }
        }

        var lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) throw new InvalidDataException("Playtime CSV contains no sessions.");
        var headers = SplitCsvLine(lines[0]);
        int gameIndex = HeaderIndex(headers, "GameBiz", "Game", "游戏");
        int processIndex = HeaderIndex(headers, "ProcessId", "PID");
        int startedIndex = HeaderIndex(headers, "Started", "Start", "开始时间");
        int endedIndex = HeaderIndex(headers, "LastSeen", "Ended", "End", "结束时间");
        int completedIndex = HeaderIndex(headers, "Completed", "完成");
        if (startedIndex < 0 || endedIndex < 0) throw new InvalidDataException("Playtime CSV requires Started and LastSeen columns.");
        var result = new List<PlaySession>();
        for (int line = 1; line < lines.Length; line++)
        {
            var fields = SplitCsvLine(lines[line]);
            string game = gameIndex >= 0 ? Field(fields, gameIndex) : defaultGameBiz ?? "";
            if (!int.TryParse(processIndex >= 0 ? Field(fields, processIndex) : "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int processId))
                processId = 0;
            if (!DateTimeOffset.TryParse(Field(fields, startedIndex), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var started) ||
                !DateTimeOffset.TryParse(Field(fields, endedIndex), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ended))
                throw new InvalidDataException($"Playtime CSV line {line + 1} contains an invalid time.");
            bool completed = completedIndex < 0 || !bool.TryParse(Field(fields, completedIndex), out bool parsed) || parsed;
            result.Add(new PlaySession(game, processId, started, ended, completed));
        }
        return result;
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

    private static void ValidateSession(PlaySession session)
    {
        if (!new GameBiz(session.GameBiz).IsKnown()) throw new InvalidDataException("Playtime record contains an unknown game.");
        if (session.LastSeen <= session.Started) throw new InvalidDataException("Playtime record must end after it starts.");
    }

    private static bool SameSession(PlaySession left, PlaySession right)
        => left.GameBiz == right.GameBiz && left.ProcessId == right.ProcessId &&
           left.Started == right.Started && left.LastSeen == right.LastSeen;

    private static int HeaderIndex(IReadOnlyList<string> headers, params string[] names)
    {
        for (int index = 0; index < headers.Count; index++)
            if (names.Any(name => string.Equals(headers[index], name, StringComparison.OrdinalIgnoreCase))) return index;
        return -1;
    }

    private static string Field(IReadOnlyList<string> fields, int index) => index >= 0 && index < fields.Count ? fields[index].Trim() : "";

    private static IReadOnlyList<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        for (int index = 0; index < line.Length; index++)
        {
            char c = line[index];
            if (c == '"') { quoted = !quoted; continue; }
            if (c == ',' && !quoted) { fields.Add(current.ToString()); current.Clear(); continue; }
            current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }
}
