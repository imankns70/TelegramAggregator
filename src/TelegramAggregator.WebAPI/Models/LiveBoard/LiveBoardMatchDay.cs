namespace TelegramAggregator.WebAPI.Models.LiveBoard;

internal static class LiveBoardMatchDay
{
    private static readonly TimeZoneInfo Tehran = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");
    private static readonly TimeSpan DayStartsAt = TimeSpan.FromHours(1);

    public static DateTimeOffset ToTehran(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Tehran);

    // Varzesh3 tabs are civil calendar dates in Tehran (midnight, not the legacy 01:00 board rollover).
    public static (DateTimeOffset Start, DateTimeOffset End) GetCalendarUtcBounds(DateTimeOffset now)
    {
        var local = ToTehran(now).Date;
        return (TimeZoneInfo.ConvertTimeToUtc(local, Tehran), TimeZoneInfo.ConvertTimeToUtc(local.AddDays(1), Tehran));
    }

    public static (DateTimeOffset Start, DateTimeOffset End) GetUtcBounds(DateTimeOffset now)
    {
        var localStart = ToTehran(now).Subtract(DayStartsAt).Date.Add(DayStartsAt);
        return (
            TimeZoneInfo.ConvertTimeToUtc(localStart, Tehran),
            TimeZoneInfo.ConvertTimeToUtc(localStart.AddDays(1), Tehran));
    }
}
