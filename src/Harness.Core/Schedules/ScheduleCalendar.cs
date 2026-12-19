using Cronos;
using Harness.Core.Model;

namespace Harness.Core.Schedules;

/// <summary>
/// Date math of schedules (spec 11 D10). Cron: standard five fields evaluated in the schedule's own time
/// zone by Cronos, which handles DST gaps and repeats; the zone never follows a later Windows change.
/// Interval: fixed rate, slots are Anchor + k * Interval, so the run time of a check never makes it drift.
/// All stored instants are UTC; no hidden jitter.
/// </summary>
public static class ScheduleCalendar
{
    public static CronExpression Cron(string expression)
    {
        try
        {
            return CronExpression.Parse(expression.Trim(), CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw HarnessException.Invalid("Неверное cron-выражение (нужно пять полей: минута час день месяц день_недели): " + ex.Message);
        }
    }

    public static TimeZoneInfo Zone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw HarnessException.Invalid($"Неизвестный часовой пояс: {id}.");
        }
    }

    /// <summary>First slot strictly after <paramref name="afterUtc"/>, or null when there is none.</summary>
    public static DateTime? Next(Schedule s, DateTime afterUtc)
    {
        afterUtc = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);
        if (s.CronExpression is { } cron)
            return Cron(cron).GetNextOccurrence(afterUtc, Zone(s.TimeZoneId), inclusive: false);
        if (s is { IntervalSeconds: { } seconds, AnchorUtc: { } anchor })
        {
            var step = TimeSpan.FromSeconds(seconds);
            if (afterUtc < anchor)
                return anchor;
            var k = (long)Math.Floor((afterUtc - anchor) / step) + 1;
            return anchor + step * k;
        }
        return null;
    }

    /// <summary>Slots in (fromUtc, toUtc]: how many were due and the latest one (counting is capped).</summary>
    public static (DateTime? Latest, int Count) Due(Schedule s, DateTime fromUtc, DateTime toUtc, int cap = 100_000)
    {
        DateTime? latest = null;
        var count = 0;
        for (var slot = Next(s, fromUtc); slot is { } t && t <= toUtc && count < cap; slot = Next(s, t))
        {
            latest = t;
            count++;
        }
        return (latest, count);
    }

    public static IReadOnlyList<DateTime> Preview(Schedule s, DateTime fromUtc, int count = 5)
    {
        var result = new List<DateTime>();
        for (var slot = Next(s, fromUtc); slot is { } t && result.Count < count; slot = Next(s, t))
            result.Add(t);
        return result;
    }
}
