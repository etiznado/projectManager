using System.Globalization;

namespace RaceIT.ProjectManager.Components.Forms;

public static class LeaveDayDisplay
{
    private static readonly TimeZoneInfo Colorado = TimeZoneInfo.TryFindSystemTimeZoneById("America/Denver", out var zone)
        ? zone
        : TimeZoneInfo.FindSystemTimeZoneById("Mountain Standard Time");

    public static string FormatDays(decimal days) => days.ToString("0.############################", CultureInfo.InvariantCulture);

    public static bool TryParseDays(string? value, out decimal days)
    {
        var input = value.AsSpan().Trim();
        var decimalPoint = input.IndexOf('.');
        days = 0;
        return (decimalPoint < 0 || input[(decimalPoint + 1)..].TrimEnd('0').Length <= 2)
            && decimal.TryParse(input, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out days);
    }

    public static string FormatRecordedDate(DateTime recordedAtUtc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(recordedAtUtc, DateTimeKind.Utc), Colorado)
            .ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
