using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Pure playtime aggregation used by the library page and acceptance fixtures.</summary>
public static class PlayTimeAnalytics
{
    public static IReadOnlyList<PlayTimeInterval> MergeEvents(
        IEnumerable<PlayTimeEvent> source,
        TimeSpan? maxGap = null)
    {
        TimeSpan gap = maxGap ?? TimeSpan.FromMinutes(1);
        var result = new List<PlayTimeInterval>();
        foreach (var group in source.GroupBy(x => (x.GameBiz, x.ProcessId)))
        {
            PlayTimeInterval? active = null;
            foreach (var item in group.OrderBy(x => x.Time))
            {
                if (item.State is PlayTimeEventState.Start or PlayTimeEventState.Play)
                {
                    if (active is null)
                    {
                        active = new PlayTimeInterval(item.GameBiz, item.ProcessId, item.Time, item.Time);
                    }
                    else if (item.Time - active.Ended > gap)
                    {
                        result.Add(active with { Interrupted = true });
                        active = new PlayTimeInterval(item.GameBiz, item.ProcessId, item.Time, item.Time);
                    }
                    else if (item.Time > active.Ended)
                    {
                        active = active with { Ended = item.Time };
                    }
                }
                else if (active is not null)
                {
                    DateTimeOffset end = item.Time < active.Started ? active.Started : item.Time;
                    result.Add(active with { Ended = end, Interrupted = item.State == PlayTimeEventState.Error });
                    active = null;
                }
            }
            if (active is not null) result.Add(active with { Interrupted = true });
        }
        return result.OrderBy(x => x.Started).ToList();
    }

    public static IReadOnlyList<PlayTimeInterval> MergeSessions(
        IEnumerable<PlaySession> sessions,
        TimeSpan? maxGap = null,
        string? gameBiz = null)
    {
        TimeSpan gap = maxGap ?? TimeSpan.Zero;
        var result = new List<PlayTimeInterval>();
        foreach (var group in sessions.Where(x => gameBiz is null || x.GameBiz == gameBiz).GroupBy(x => x.GameBiz))
        {
            PlayTimeInterval? active = null;
            foreach (var session in group.OrderBy(x => x.Started))
            {
                var current = new PlayTimeInterval(session.GameBiz, session.ProcessId, session.Started, session.LastSeen);
                if (current.Duration <= TimeSpan.Zero) continue;
                if (active is null || current.Started - active.Ended > gap)
                {
                    if (active is not null) result.Add(active);
                    active = current;
                }
                else if (current.Ended > active.Ended)
                {
                    active = active with { Ended = current.Ended };
                }
            }
            if (active is not null) result.Add(active);
        }
        return result.OrderBy(x => x.Started).ToList();
    }

    public static IReadOnlyList<PlayTimeDailyStat> BuildDaily(
        IEnumerable<PlayTimeSessionLike> sessions,
        TimeZoneInfo? zone = null,
        DateOnly? from = null,
        DateOnly? to = null)
    {
        zone ??= TimeZoneInfo.Local;
        var totals = new Dictionary<DateOnly, (TimeSpan Duration, int Sessions)>();
        foreach (var session in sessions)
        {
            DateTimeOffset cursor = session.Started;
            DateTimeOffset end = session.Ended;
            if (end <= cursor) continue;
            while (cursor < end)
            {
                DateTime localDate = TimeZoneInfo.ConvertTime(cursor, zone).Date;
                var date = DateOnly.FromDateTime(localDate);
                DateTime nextLocal = localDate.Date.AddDays(1);
                DateTimeOffset next = new(nextLocal, zone.GetUtcOffset(nextLocal));
                DateTimeOffset pieceEnd = end < next ? end : next;
                if ((!from.HasValue || date >= from.Value) && (!to.HasValue || date <= to.Value))
                {
                    var old = totals.GetValueOrDefault(date);
                    totals[date] = (old.Duration + (pieceEnd - cursor), old.Sessions + 1);
                }
                cursor = pieceEnd;
            }
        }
        return totals.OrderBy(x => x.Key).Select(x => new PlayTimeDailyStat(x.Key, x.Value.Duration, x.Value.Sessions)).ToList();
    }

    public static IReadOnlyList<PlayTimeDailyStat> BuildDaily(
        IEnumerable<PlaySession> sessions,
        TimeZoneInfo? zone = null,
        DateOnly? from = null,
        DateOnly? to = null)
        => BuildDaily(MergeSessions(sessions).Select(x => new PlayTimeSessionLike(x.Started, x.Ended)), zone, from, to);

    public static IReadOnlyList<PlayTimeChartPoint> BuildChart(
        IEnumerable<PlaySession> sessions,
        PlayTimeChartRange range,
        DateOnly today,
        TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        if (range is PlayTimeChartRange.All or PlayTimeChartRange.Banners or PlayTimeChartRange.Versions)
        {
            // Fixed statistical periods ending today, rather than official patch dates.
            // Some games have extended patches, so do not assign official version names.
            var history = BuildDaily(sessions, zone, to: today);
            int period = range == PlayTimeChartRange.Versions ? 42 : range == PlayTimeChartRange.Banners ? 21 : 1;
            DateOnly earliest = history.Count == 0 ? today : history.Min(x => x.Date);
            var buckets = new List<PlayTimeChartPoint>();
            int periods = (today.DayNumber - earliest.DayNumber) / period + 1;
            for (int i = periods - 1; i >= 0; i--)
            {
                var end = today.AddDays(-i * period);
                var start = end.AddDays(1 - period);
                var duration = history.Where(x => x.Date >= start && x.Date <= end)
                    .Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration);
                string label = period == 1 ? start.ToString("MM-dd", CultureInfo.InvariantCulture)
                    : $"{start:MM-dd}–{end:MM-dd}";
                buckets.Add(new PlayTimeChartPoint(label, start, end, duration));
            }
            return buckets;
        }
        DateOnly first;
        int count;
        if (range == PlayTimeChartRange.Weeks)
        {
            int sinceMonday = ((int)today.DayOfWeek + 6) % 7;
            first = today.AddDays(-sinceMonday - 11 * 7);
            count = 12;
        }
        else if (range == PlayTimeChartRange.Months)
        {
            first = new DateOnly(today.Year, today.Month, 1).AddMonths(-11);
            count = 12;
        }
        else if (range == PlayTimeChartRange.Years)
        {
            first = new DateOnly(today.Year, 1, 1).AddYears(-11);
            count = 12;
        }
        else
        {
            first = today.AddDays(-14);
            count = 15;
        }
        var daily = BuildDaily(sessions, zone, first, today).ToDictionary(x => x.Date);
        var result = new List<PlayTimeChartPoint>(count);
        for (int index = 0; index < count; index++)
        {
            DateOnly start = range switch
            {
                PlayTimeChartRange.Weeks => first.AddDays(index * 7),
                PlayTimeChartRange.Months => first.AddMonths(index),
                PlayTimeChartRange.Years => first.AddYears(index),
                _ => first.AddDays(index),
            };
            DateOnly end = range switch
            {
                PlayTimeChartRange.Weeks => start.AddDays(6),
                PlayTimeChartRange.Months => start.AddMonths(1).AddDays(-1),
                PlayTimeChartRange.Years => start.AddYears(1).AddDays(-1),
                _ => start,
            };
            TimeSpan duration = daily.Where(x => x.Key >= start && x.Key <= end).Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Value.Duration);
            string label = range switch
            {
                PlayTimeChartRange.Weeks => start.ToString("MM-dd", CultureInfo.InvariantCulture),
                PlayTimeChartRange.Months => start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                PlayTimeChartRange.Years => start.ToString("yyyy", CultureInfo.InvariantCulture),
                _ => start.ToString("MM-dd", CultureInfo.InvariantCulture),
            };
            result.Add(new PlayTimeChartPoint(label, start, end, duration));
        }
        return result;
    }

    public static IReadOnlyList<PlayTimeDailyStat> BuildHeatmap(
        IEnumerable<PlaySession> sessions,
        DateOnly today,
        TimeZoneInfo? zone = null)
    {
        int sinceMonday = ((int)today.DayOfWeek + 6) % 7;
        DateOnly first = today.AddDays(-sinceMonday - 51 * 7);
        var daily = BuildDaily(sessions, zone, first, today).ToDictionary(x => x.Date);
        var result = new List<PlayTimeDailyStat>((today.DayNumber - first.DayNumber) + 1);
        for (DateOnly date = first; date <= today; date = date.AddDays(1))
            result.Add(daily.GetValueOrDefault(date) ?? new PlayTimeDailyStat(date, TimeSpan.Zero, 0));
        return result;
    }

    public static PlayTimeMetrics Calculate(
        IEnumerable<PlaySession> sessions,
        DateTimeOffset now,
        TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var list = sessions.ToList();
        var intervals = MergeSessions(list);
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
        var daily = BuildDaily(intervals.Select(x => new PlayTimeSessionLike(x.Started, x.Ended)), zone);
        TimeSpan total = intervals.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration);
        TimeSpan todayTime = daily.FirstOrDefault(x => x.Date == today)?.Duration ?? TimeSpan.Zero;
        DateOnly lastSevenStart = today.AddDays(-6);
        TimeSpan lastSeven = daily.Where(x => x.Date >= lastSevenStart && x.Date <= today)
            .Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration);
        var activeDays = daily.Where(x => x.Duration > TimeSpan.Zero).ToList();
        var maxDay = activeDays.OrderByDescending(x => x.Duration).ThenBy(x => x.Date).FirstOrDefault();
        return new PlayTimeMetrics(total, todayTime, lastSeven,
            activeDays.Count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(activeDays.Sum(x => x.Duration.Ticks) / activeDays.Count),
            maxDay?.Date, maxDay?.Duration ?? TimeSpan.Zero,
            intervals.Count == 0 ? TimeSpan.Zero : intervals.Max(x => x.Duration),
            intervals.OrderByDescending(x => x.Ended).FirstOrDefault(), intervals.Count, daily);
    }
}

public sealed record PlayTimeSessionLike(DateTimeOffset Started, DateTimeOffset Ended);
