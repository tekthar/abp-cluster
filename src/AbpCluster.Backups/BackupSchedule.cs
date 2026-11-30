using System.Globalization;

namespace AbpCluster.Backups;

/// <summary>The schedule's arithmetic: times of day in the site's time zone, as the instants they fall on.</summary>
public static class BackupSchedule
{
    public static readonly IReadOnlyList<string> DefaultTimes = ["02:00", "14:00"];
    public const int DefaultKeepDays = 7;
    public const int MaxTimes = 24;
    public const int MaxKeepDays = 365;

    /// <summary>How long after its slot a backup missed while no server ran is still made when one starts.</summary>
    public static readonly TimeSpan CatchUp = TimeSpan.FromHours(6);

    /// <summary>A time of day as the schedule keeps it (<c>HH:mm</c>), or null when it isn't one.</summary>
    public static string? Normalize(string? time) =>
        TimeOnly.TryParseExact(time?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly t)
            ? t.ToString("HH:mm", CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The latest slot at or before <paramref name="now"/> (UTC), within <see cref="CatchUp"/>; null when there's none.
    /// A time that doesn't exist on a day (a clock moving forward) is that day's next instant; one that happens twice
    /// (moving back) is its first.
    /// </summary>
    public static DateTime? DueSlot(IEnumerable<string> times, TimeZoneInfo zone, DateTime now)
    {
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        DateTime? latest = null;
        foreach (string time in times)
        {
            if (Normalize(time) is not { } t)
            {
                continue;
            }

            TimeOnly at = TimeOnly.ParseExact(t, "HH:mm", CultureInfo.InvariantCulture);
            foreach (DateOnly day in new[] { DateOnly.FromDateTime(local), DateOnly.FromDateTime(local).AddDays(-1) })
            {
                DateTime slot = ToUtc(day.ToDateTime(at), zone);
                if (slot <= now && now - slot <= CatchUp && (latest is null || slot > latest))
                {
                    latest = slot;
                }
            }
        }

        return latest;
    }

    /// <summary>The next slot after <paramref name="now"/> (UTC), for the page to say when the next backup is.</summary>
    public static DateTime? NextSlot(IEnumerable<string> times, TimeZoneInfo zone, DateTime now)
    {
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        DateTime? next = null;
        foreach (string time in times)
        {
            if (Normalize(time) is not { } t)
            {
                continue;
            }

            TimeOnly at = TimeOnly.ParseExact(t, "HH:mm", CultureInfo.InvariantCulture);
            foreach (DateOnly day in new[] { DateOnly.FromDateTime(local), DateOnly.FromDateTime(local).AddDays(1) })
            {
                DateTime slot = ToUtc(day.ToDateTime(at), zone);
                if (slot > now && (next is null || slot < next))
                {
                    next = slot;
                }
            }
        }

        return next;
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        DateTime unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddMinutes(1);
        }

        // An ambiguous time (the hour that happens twice) is its first: the earlier UTC instant, with the larger offset.
        TimeSpan offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified).Max() : zone.GetUtcOffset(unspecified);
        return DateTime.SpecifyKind(unspecified - offset, DateTimeKind.Utc);
    }
}
