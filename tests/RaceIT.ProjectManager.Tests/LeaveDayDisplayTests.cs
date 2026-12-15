using RaceIT.ProjectManager.Components.Forms;

namespace RaceIT.ProjectManager.Tests;

public sealed class LeaveDayDisplayTests
{
    [Theory]
    [InlineData("0.00", "0")]
    [InlineData("2.00", "2")]
    [InlineData("0.50", "0.5")]
    [InlineData("1.5", "1.5")]
    [InlineData("0.75", "0.75")]
    public void Quantities_have_a_decimal_point_and_no_trailing_zeroes(string input, string expected)
    {
        Assert.True(LeaveDayDisplay.TryParseDays(input, out var days));
        Assert.Equal(expected, LeaveDayDisplay.FormatDays(days));
    }

    [Fact]
    public void Ledger_displays_an_hour_of_an_eight_hour_workday_exactly()
    {
        Assert.Equal("0.125", LeaveDayDisplay.FormatDays(0.125m));
        Assert.False(LeaveDayDisplay.TryParseDays("0.125", out _));
    }

    [Theory]
    [InlineData("0,50")]
    [InlineData("0.501")]
    [InlineData("0.51000000000000000000000000001")]
    public void Quantities_reject_commas_and_excess_precision(string input) =>
        Assert.False(LeaveDayDisplay.TryParseDays(input, out _));

    [Theory]
    [InlineData(12, 6, 59, "08/12/2026")]
    [InlineData(12, 7, 0, "09/12/2026")]
    [InlineData(12, 5, 30, "08/12/2026")]
    [InlineData(7, 5, 59, "08/07/2026")]
    [InlineData(7, 6, 0, "09/07/2026")]
    public void Recorded_date_converts_stored_utc_to_denver_in_winter_and_summer(
        int month, int hour, int minute, string expected)
    {
        var stored = new DateTime(2026, month, 9, hour, minute, 0, DateTimeKind.Unspecified);
        Assert.Equal(expected, LeaveDayDisplay.FormatRecordedDate(stored));
    }
}
