using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Components.Forms;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeekAbsenceDialogTests
{
    [Fact]
    public async Task Select_across_weeks_then_approve_from_last_day_and_validate_a_return_in_Spanish()
    {
        await using var f = await Fixture.CreateAsync();
        var monday = DefaultWeekPreferenceTests.Monday;
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            foreach (var (day, hours) in new[] { (DayOfWeek.Friday, "08.00"), (DayOfWeek.Saturday, "05.00"), (DayOfWeek.Monday, "08.00") })
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO PersonWorkdays(PersonId, DayOfWeek, WorkingHours) VALUES (2, {(int)day}, {hours})");
            db.LeaveDayMovements.Add(new() { PersonId = 2, Type = LeaveDayType.Vacation, Direction = LeaveDayDirection.Credit, Days = 3, RecordedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var week = await f.Plan(2).GetWeekAsync(monday);
        var owner = f.Absences(2);
        var admin = f.Absences(1);
        await using var ownerServices = Services(owner);
        await using var ownerRender = new DialogRenderer(ownerServices);
        await ownerRender.Dispatcher.InvokeAsync(async () =>
        {
            var ownerDialog = ownerRender.CreateAbsenceDialog();
            var page = ownerRender.BeginRenderingComponent(ownerDialog, Parameters(monday, week.Layout.WorkingDays, owner: true));
            await ownerDialog.OpenAsync(null, "request");
            Assert.Contains(">Permiso</option>", page.ToHtmlString());
            await ownerRender.CheckDayAsync(ownerDialog, 4);
            await ownerRender.CheckDayAsync(ownerDialog, 5);
            await ownerRender.CheckDayAsync(ownerDialog, 6); // A disabled zero-hour date also rejects a stale event.
            await ownerRender.SetHoursAsync(ownerDialog, 0, "2");
            await ownerRender.ClickAsync(ownerDialog, "Siguiente →");
            await ownerRender.CheckDayAsync(ownerDialog, 0);
            await ownerRender.SetHoursAsync(ownerDialog, 2, "3");
            await ownerRender.SubmitAsync(ownerDialog);
            Assert.False(ownerDialog.IsOpen);
        });
        var last = Assert.Single((await f.Plan(2).GetWeekAsync(monday.AddDays(7))).Absences);
        var lines = await owner.ReadRequestDaysAsync(last.Id);
        Assert.Equal(new[] { monday.AddDays(4), monday.AddDays(5), monday.AddDays(7) }, lines.Select(l => l.Date));
        Assert.Equal(new[] { 2m, 5m, 3m }, lines.Select(l => l.Hours));
        await using var adminServices = Services(admin);
        await using var adminRender = new DialogRenderer(adminServices);
        await adminRender.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = adminRender.CreateAbsenceDialog();
            var page = adminRender.BeginRenderingComponent(dialog, Parameters(monday.AddDays(7), [], owner: false));
            await dialog.OpenAsync(last, "last-block");
            Assert.Contains("Fechas de la solicitud", page.ToHtmlString());
            await adminRender.ClickAsync(dialog, "Aprobar solicitud completa");
            Assert.False(dialog.IsOpen);
        });
        var approved = await owner.ReadRequestDaysAsync(last.Id);
        Assert.All(approved, line => Assert.Equal(AbsenceStatus.Approved, line.Status));
        await ownerRender.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = ownerRender.CreateAbsenceDialog();
            var page = ownerRender.BeginRenderingComponent(dialog, Parameters(monday, week.Layout.WorkingDays, owner: true));
            await dialog.OpenAsync(approved[0], "first-block");
            await ownerRender.ClickAsync(dialog, "Solicitar devolución");
            await ownerRender.SetHoursAsync(dialog, 0, "3");
            await ownerRender.SubmitAsync(dialog);
            Assert.Contains("Puedes devolver como máximo 2 h", System.Net.WebUtility.HtmlDecode(page.ToHtmlString()));
            Assert.True(dialog.IsOpen);
            await ownerRender.SetHoursAsync(dialog, 0, "2");
            await ownerRender.SubmitAsync(dialog);
            Assert.False(dialog.IsOpen);
        });
        var pending = (await f.Plan(2).GetWeekAsync(monday)).Absences.Single(b => b.Id == approved[0].Id).PendingReturn;
        Assert.Equal(2m, pending!.Hours);
    }

    private static ServiceProvider Services(WeeklyAbsenceService absences) =>
        new ServiceCollection().AddLogging().AddSingleton(absences).AddSingleton<IJSRuntime, StaticJs>().BuildServiceProvider();

    private static ParameterView Parameters(DateOnly monday, IReadOnlyList<WeekDayInfo> workdays, bool owner) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(WeekAbsenceDialog.WeekStart)] = monday,
            [nameof(WeekAbsenceDialog.WorkingDays)] = workdays,
            [nameof(WeekAbsenceDialog.IsOwner)] = owner,
            [nameof(WeekAbsenceDialog.IsAdmin)] = !owner
        });
}
