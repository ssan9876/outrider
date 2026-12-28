using Beacon.Server.Data;

namespace Beacon.Server.Patching;

/// <summary>Works out a ring's maintenance windows in its own time zone, including changes to and from summer time.</summary>
public static class PatchWindow
{
    public static (DateTimeOffset Start, DateTimeOffset End)? Current(PatchRing ring, DateTimeOffset now) =>
        All(ring, now).Where(w => w.Start <= now && now < w.End).OrderByDescending(w => w.Start).Cast<(DateTimeOffset, DateTimeOffset)?>().FirstOrDefault();

    public static DateTimeOffset? Next(PatchRing ring, DateTimeOffset now) =>
        All(ring, now).Where(w => w.Start > now).Select(w => (DateTimeOffset?)w.Start).Min();

    private static IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> All(PatchRing ring, DateTimeOffset now)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(ring.TimeZone, out var zone)) yield break;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        for (var i = -2; i <= 8; i++)
        {
            var day = today.AddDays(i);
            if (!ring.Days.Contains((int)day.DayOfWeek)) continue;
            var local = day.AddMinutes(ring.StartMinute);
            if (zone.IsInvalidTime(local)) local = local.AddHours(1); // Skipped when the clocks go forward.
            var start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
            yield return (start, start.AddMinutes(ring.DurationMinutes));
        }
    }
}
