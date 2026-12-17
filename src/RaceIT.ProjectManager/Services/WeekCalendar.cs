namespace RaceIT.ProjectManager.Services;

internal static class WeekCalendar
{
    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
    public const string ClosedMessage = "Semana cerrada. Ya no puedes registrar horas en esta semana.";

    public static DateTimeOffset Midnight(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), Denver);

    public static DateTimeOffset ClosesAt(DateOnly weekStart) => Midnight(weekStart.AddDays(7));
}
