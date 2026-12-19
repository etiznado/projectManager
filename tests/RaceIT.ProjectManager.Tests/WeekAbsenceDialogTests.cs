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
        await using var ownerServices = Services(f, 2);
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
        await using var adminServices = Services(f, 1);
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

    [Fact]
    public async Task Choosing_absence_type_reads_own_exact_balance_and_keeps_the_draft_without_writing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var monday = DefaultWeekPreferenceTests.Monday;
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId, DayOfWeek, WorkingHours) VALUES (2, 1, '07.00')");
            db.LeaveDayMovements.AddRange(
                new() { PersonId = 1, Type = LeaveDayType.Vacation, Direction = LeaveDayDirection.Credit, Days = 5 },
                new() { PersonId = 2, Type = LeaveDayType.Sick, Direction = LeaveDayDirection.Credit,
                    FractionNumerator = 1, FractionDenominator = 7 },
                new() { PersonId = 2, Type = LeaveDayType.Compensatory, Direction = LeaveDayDirection.Credit, Days = 2.5m });
            await db.SaveChangesAsync();
        }
        var workdays = (await fixture.Plan(2).GetWeekAsync(monday)).Layout.WorkingDays;
        await using var services = Services(fixture, 2);
        await using var renderer = new DialogRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = renderer.CreateAbsenceDialog();
            var page = renderer.BeginRenderingComponent(dialog, Parameters(monday, workdays, owner: true));
            await dialog.OpenAsync(null, "request");
            string Html() => System.Net.WebUtility.HtmlDecode(page.ToHtmlString());
            void Balance(string label, string value) =>
                Assert.Matches($@"Saldo disponible de {label}:\s*<strong[^>]*>{value}</strong>", Html());

            Balance("Vacaciones", "0 días");
            await renderer.CheckDayAsync(dialog, 0);
            await renderer.SetHoursAsync(dialog, 0, "2");
            await renderer.ChangeAbsenceTypeAsync(dialog, nameof(AbsenceType.Sick));
            Balance("Enfermedad", "1/7 días");
            await renderer.ChangeAbsenceTypeAsync(dialog, nameof(AbsenceType.Compensatory));
            Balance("Descanso compensatorio", "2[.]5 días");
            await renderer.ChangeAbsenceTypeAsync(dialog, nameof(AbsenceType.Unpaid));
            Assert.Contains("Permiso no consume saldo.", Html());
            Assert.DoesNotContain("Saldo disponible de ", Html());
            await renderer.ChangeAbsenceTypeAsync(dialog, nameof(AbsenceType.Vacation));
            Balance("Vacaciones", "0 días");
            Assert.Contains("Horas del ", Html());
            Assert.Matches("""<input(?=[^>]*type="number")(?=[^>]*value="2")[^>]*>""", Html());
        });

        await using var readback = await fixture.Factory.CreateDbContextAsync();
        Assert.Empty(await readback.WeekAbsences.ToListAsync());
        Assert.Equal(3, await readback.LeaveDayMovements.CountAsync());
        var ledger = await fixture.LeaveDays(2).ReadOwnAsync();
        Assert.Equal("0", ledger.DisplayBalance(LeaveDayType.Vacation));
        Assert.Equal("1/7", ledger.DisplayBalance(LeaveDayType.Sick));
    }

    private static ServiceProvider Services(Fixture fixture, int person) =>
        new ServiceCollection().AddLogging().AddSingleton(fixture.Absences(person)).AddSingleton(fixture.LeaveDays(person))
            .AddSingleton<IJSRuntime, StaticJs>().BuildServiceProvider();

    private static ParameterView Parameters(DateOnly monday, IReadOnlyList<WeekDayInfo> workdays, bool owner) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(WeekAbsenceDialog.WeekStart)] = monday,
            [nameof(WeekAbsenceDialog.WorkingDays)] = workdays,
            [nameof(WeekAbsenceDialog.IsOwner)] = owner,
            [nameof(WeekAbsenceDialog.IsAdmin)] = !owner
        });
}
