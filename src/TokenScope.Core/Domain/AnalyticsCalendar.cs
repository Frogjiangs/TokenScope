namespace TokenScope.Core.Domain;

/// <summary>Resolve every boundary separately. A local day is not an elapsed 24 hours.</summary>
internal static class AnalyticsCalendar
{
    public static TimeZoneInfo Resolve(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException("Unknown time zone. Specify an IANA tz such as America/New_York.", "tz", e);
        }
    }

    public static DateTimeOffset Start(DateTimeOffset at, TimeZoneInfo zone, string period)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        if (period == "hour")
            return local.AddTicks(-local.Ticks % TimeSpan.TicksPerHour).ToUniversalTime();
        var date = local.Date;
        return Midnight(period switch
        {
            "week" => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
            "month" => date.AddDays(1 - date.Day),
            _ => date
        }, zone);
    }

    public static DateTimeOffset End(DateTimeOffset start, TimeZoneInfo zone, string period)
    {
        if (period == "hour") return start.AddHours(1);
        var date = TimeZoneInfo.ConvertTime(start, zone).Date;
        return Midnight(period switch
        {
            "week" => date.AddDays(7),
            "month" => date.AddMonths(1),
            _ => date.AddDays(1)
        }, zone);
    }

    public static DateTimeOffset Midnight(DateTime date, TimeZoneInfo zone)
    {
        var time = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        // Some zones skip midnight or repeat it: take the first real instant.
        while (zone.IsInvalidTime(time)) time = time.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(time)
            ? zone.GetAmbiguousTimeOffsets(time).Max() : zone.GetUtcOffset(time);
        return new DateTimeOffset(time, offset).ToUniversalTime();
    }
}
