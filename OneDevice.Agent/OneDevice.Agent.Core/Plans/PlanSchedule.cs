using System.Globalization;

namespace OneDevice.Agent.Core.Plans;

/// <summary>
///     When the agent starts a plan on its own: one or more times of day, optionally only on some weekdays, in a time
///     zone. Written in the plan as <c>schedule: { daily: "22:00", days: [mon, fri], timeZone: Europe/Berlin }</c>.
/// </summary>
/// <param name="Times">Times of day, sorted, at least one.</param>
/// <param name="Days">Weekdays, Monday first; null = every day.</param>
/// <param name="TimeZone">IANA (or Windows) time zone id as written; null = the PC's time zone.</param>
public sealed record PlanSchedule(IReadOnlyList<TimeOnly> Times, IReadOnlyList<DayOfWeek>? Days, string? TimeZone)
{
    private static readonly string[] Short = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    /// <summary>The schedule's time zone; <paramref name="local" /> when none is written.</summary>
    public TimeZoneInfo Zone(TimeZoneInfo? local = null) =>
        TimeZone != null && TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone)
            ? zone
            : local ?? TimeZoneInfo.Local;

    /// <summary>Whether the schedule runs on that day.</summary>
    public bool RunsOn(DayOfWeek day) => Days == null || Days.Contains(day);

    /// <summary>"Mon–Fri 22:00 Europe/Berlin", "Daily 06:00, 22:00 (PC time, W. Europe Standard Time)".</summary>
    public string Text(TimeZoneInfo? local = null)
    {
        var times = string.Join(", ", Times.Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)));
        var zone = TimeZone ?? $"(PC time, {(local ?? TimeZoneInfo.Local).Id})";
        return $"{DaysText()} {times} {zone}";
    }

    /// <summary>The day names as written in a plan: mon … sun.</summary>
    public IReadOnlyList<string>? DayNames => Days?.Select(d => Short[DayIndex(d)]).ToList();

    private string DaysText()
    {
        if (Days == null) return "Daily";
        var index = Days.Select(DayIndex).Order().ToList();
        string Name(int i) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Short[i]);
        var contiguous = index.Count >= 3 && index[^1] - index[0] == index.Count - 1;
        return contiguous ? $"{Name(index[0])}–{Name(index[^1])}" : string.Join(", ", index.Select(Name));
    }

    /// <summary>Monday = 0 … Sunday = 6.</summary>
    public static int DayIndex(DayOfWeek day) => ((int)day + 6) % 7;

    /// <summary>"mon", "Monday", "MON" → Monday; null when not a day.</summary>
    public static DayOfWeek? ParseDay(string text)
    {
        var t = text.Trim().ToLowerInvariant();
        for (var i = 0; i < Short.Length; i++)
        {
            var day = (DayOfWeek)((i + 1) % 7);
            if (t == Short[i] || t == day.ToString().ToLowerInvariant()) return day;
        }

        return null;
    }
}

/// <summary>
///     The moments a schedule fires, computed in the schedule's time zone so a slot stays at the same local time over
///     daylight-saving changes. A local time that does not exist that night (clocks go forward) fires at the first
///     moment after the gap; a local time that occurs twice (clocks go back) fires once, at the first occurrence.
/// </summary>
public static class ScheduleClock
{
    /// <summary>The longest span <see cref="SlotsBetween" /> looks back (a PC off for months lists a month).</summary>
    public static readonly TimeSpan MaxLookBack = TimeSpan.FromDays(31);

    /// <summary>The first slot after <paramref name="after" />, or null when the schedule has no times.</summary>
    public static DateTimeOffset? NextAfter(PlanSchedule schedule, DateTimeOffset after, TimeZoneInfo zone)
    {
        if (schedule.Times.Count == 0) return null;
        var start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime).AddDays(-1);
        for (var d = 0; d < 10; d++)
        {
            var next = SlotsOn(schedule, start.AddDays(d), zone).Where(s => s > after).Order().FirstOrDefault();
            if (next != default) return next;
        }

        return null;
    }

    /// <summary>The slots in (<paramref name="from" />, <paramref name="to" />], oldest first.</summary>
    public static IReadOnlyList<DateTimeOffset> SlotsBetween(PlanSchedule schedule, DateTimeOffset from,
        DateTimeOffset to, TimeZoneInfo zone)
    {
        if (to <= from) return [];
        if (to - from > MaxLookBack) from = to - MaxLookBack;
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime).AddDays(-1);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).DateTime).AddDays(1);
        var slots = new List<DateTimeOffset>();
        for (var day = first; day <= last; day = day.AddDays(1))
            slots.AddRange(SlotsOn(schedule, day, zone).Where(s => s > from && s <= to));
        return slots.Distinct().Order().ToList();
    }

    /// <summary>The slots of one local date (none when the schedule skips that weekday).</summary>
    public static IEnumerable<DateTimeOffset> SlotsOn(PlanSchedule schedule, DateOnly date, TimeZoneInfo zone) =>
        schedule.RunsOn(date.DayOfWeek) ? schedule.Times.Select(t => At(date, t, zone)) : [];

    /// <summary>The moment a local date and time happens in the zone, with the daylight-saving rules above.</summary>
    public static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        // clocks go forward: the time does not exist; take the first minute after the gap
        for (var i = 0; i < 24 * 60 && zone.IsInvalidTime(local); i++)
            local = local.AddMinutes(1).AddSeconds(-local.Second);
        // clocks go back: the time happens twice; the larger offset is the first occurrence
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
