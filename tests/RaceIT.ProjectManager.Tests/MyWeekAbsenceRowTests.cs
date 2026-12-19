using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class MyWeekAbsenceRowTests
{
    [Fact]
    public async Task Own_week_renders_template_generation_inside_a_closed_disclosure_below_the_plan()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.BeginRenderingComponent(renderer.CreateWeek(), ParameterView.Empty);
            await page.QuiescenceTask;
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            var panel = Regex.Match(html, """<details (?<attributes>class="panel week-template-panel"[^>]*)>(.*?)</details>""", RegexOptions.Singleline);
            Assert.True(panel.Success);
            Assert.DoesNotContain(" open", panel.Groups["attributes"].Value);
            Assert.True(html.IndexOf("Horas acumuladas por día", StringComparison.Ordinal) < panel.Index);
            Assert.Matches("<summary[^>]*><h2[^>]*>Generar desde plantilla</h2></summary>", panel.Value);
            Assert.Contains("Nombre de la carrera", panel.Value);
            Assert.Contains("Año", panel.Value);
        });
    }

    [Theory]
    [InlineData(AbsenceType.Vacation, true)]
    [InlineData(AbsenceType.Compensatory, true)]
    [InlineData(AbsenceType.Sick, false)]
    [InlineData(AbsenceType.Unpaid, false)]
    public async Task Week_rows_keep_request_identity_visible_dates_and_individual_block_actions(AbsenceType type, bool grouped)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var request = Guid.NewGuid();
        var single = new WeekAbsence { PersonId = 2, Type = type, Date = monday, Hours = 3, RemainingHours = 3 };
        var blocks = new[] { 0, 1, 2, 3, 4, 5, 7, 9, 14 }.Select(offset =>
        {
            var hours = offset is 0 or 5 ? 5 : 8;
            return new WeekAbsence { PersonId = 2, Type = type, RequestGroupId = request, Date = monday.AddDays(offset),
                Hours = hours, RemainingHours = hours, Status = AbsenceStatus.Approved };
        }).ToArray();
        blocks[7].Returns.Add(new AbsenceReturn { Hours = 1, Status = AbsenceStatus.Pending });
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.WeekAbsences.Add(single);
            db.WeekAbsences.AddRange(blocks);
            // Keep the intervening Tuesday visible even during a week with no Tuesday absence.
            await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,2,'08.00')");
            await db.SaveChangesAsync();
        }
        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(page.ToHtmlString());
            string[] Rows() => Html().Split("class=\"absence-row timeline-lanes", StringSplitOptions.None).Skip(1).ToArray();
            static int[] Ids(string row) => Regex.Matches(row, "id=\"week-absence-([0-9]+)\"")
                .Select(match => int.Parse(match.Groups[1].Value)).ToArray();

            var first = Rows();
            Assert.Equal(grouped ? 2 : 7, first.Length);
            Assert.Contains("class=\"timeline-strip absence-strip\" aria-label=\"Ausencias\"", Html());
            Assert.True(Html().IndexOf("Horas acumuladas por día", StringComparison.Ordinal) <
                Html().IndexOf("aria-label=\"Ausencias\"", StringComparison.Ordinal));
            Assert.Contains(first, row => Ids(row).SequenceEqual([single.Id]));
            if (grouped)
            {
                var full = Assert.Single(first, row => Ids(row).Length == 6);
                Assert.Equal(blocks.Take(6).Select(b => b.Id), Ids(full));
                Assert.Contains(">5 h · Aprobada</span>", full);
                Assert.Contains(">8 h · Aprobada</span>", full);
            }
            else Assert.All(first, row => Assert.Single(Ids(row)));

            await renderer.ClickAsync(week, "Siguiente →");
            var next = Rows();
            Assert.Equal(grouped ? 1 : 2, next.Length);
            Assert.Equal(blocks.Skip(6).Take(2).Select(b => b.Id), next.SelectMany(Ids));
            if (grouped)
            {
                Assert.Contains("grid-column:1;", next[0]);
                Assert.Contains("grid-column:3;", next[0]);
                Assert.DoesNotContain("grid-column:2;", next[0]);
            }
            Assert.Single(Regex.Matches(Html(), "class=\"return-mark\""));
            await renderer.ClickAsync(week, "Siguiente →");
            Assert.Equal(new[] { blocks[8].Id }, Ids(Assert.Single(Rows())));
            await renderer.ClickAsync(week, "Siguiente →");
            Assert.Empty(Rows());
            await renderer.ClickAsync(week, "← Anterior");
            await renderer.ClickAsync(week, "← Anterior");
            await renderer.ClickByIdAsync(week, $"week-absence-{blocks[7].Id}");
            var date = blocks[7].Date.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("es-MX"));
            Assert.Matches($@"Fecha</dt>\s*<dd[^>]*>{Regex.Escape(date)}</dd>", Html());
            Assert.Contains("Aprobar devolución", Html());
        });
    }

    [Fact]
    public async Task Weekly_notice_opens_the_exact_request_and_switches_to_an_older_return_without_its_newer_actions()
    {
        await using var fixture = await Fixture.CreateAsync();
        var monday = DefaultWeekPreferenceTests.Monday;
        var groupId = Guid.NewGuid();
        var rejected = Absence(monday.AddDays(9), AbsenceStatus.Rejected, 3, groupId);
        var earlierDay = Absence(monday.AddDays(4), AbsenceStatus.Rejected, 2, groupId);
        var approved = Absence(monday.AddDays(17), AbsenceStatus.Approved, 4, Guid.NewGuid());
        var olderReturn = new AbsenceReturn { Hours = 1, Status = AbsenceStatus.Rejected };
        var pendingReturn = new AbsenceReturn { Hours = 2, Status = AbsenceStatus.Pending };
        approved.Returns.AddRange([olderReturn, pendingReturn]);
        Notification absenceNotice, returnNotice, pendingNotice, foreignNotice, activityNotice;
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.WeekAbsences.AddRange(rejected, earlierDay, approved);
            await db.SaveChangesAsync();
            absenceNotice = Notice(1, NotificationKind.AbsenceRequested, rejected.Id);
            returnNotice = Notice(1, NotificationKind.ReturnRequested, olderReturn.Id);
            pendingNotice = Notice(1, NotificationKind.ReturnRequested, pendingReturn.Id);
            foreignNotice = Notice(2, NotificationKind.AbsenceRejected, rejected.Id);
            activityNotice = Notice(1, NotificationKind.ActivityAssigned, 1);
            db.Notifications.AddRange(absenceNotice, returnNotice, pendingNotice, foreignNotice, activityNotice);
            await db.SaveChangesAsync();
        }

        var navigation = new NoticeNavigation("/mi-semana");
        var session = new AdminSession();
        session.PauseInitialRead();
        var services = Services(fixture).AddSingleton<AuthenticationStateProvider>(session)
            .AddSingleton<NavigationManager>(navigation).AddSupplyValueFromQueryProvider();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            navigation.NavigateTo($"/mi-semana?aviso={absenceNotice.Id}");
            session.ResumeInitialRead();
            await page.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(page.ToHtmlString());
            void Field(string name, string expected) =>
                Assert.Matches($@"<dt[^>]*>{Regex.Escape(name)}</dt>\s*<dd[^>]*>{Regex.Escape(expected)}</dd>", Html());
            var date = System.Globalization.CultureInfo.GetCultureInfo("es-MX");
            Assert.Contains(monday.AddDays(7).ToString("ddd d MMM", date), Html());
            Assert.Contains("Actividades en solo lectura", Html());
            Assert.Contains("Detalle de ausencia", Html());
            Field("Solicitante", "Otro usuario");
            Field("Horas solicitadas", "3 h");
            Field("Estado", "Rechazada");
            Assert.Contains(earlierDay.Date.ToString("dddd d MMMM yyyy", date), Html());
            Assert.DoesNotContain($"id=\"week-absence-{rejected.Id}\"", Html());
            Assert.DoesNotContain("Aprobar solicitud", Html());

            navigation.NavigateTo($"/mi-semana?aviso={returnNotice.Id}");
            Assert.Contains(monday.AddDays(14).ToString("ddd d MMM", date), Html());
            Assert.Contains("Detalle de devolución", Html());
            Field("Devolución", $"#{olderReturn.Id}");
            Field("Horas de devolución", "1 h");
            Field("Estado de devolución", "Rechazada");
            Assert.DoesNotContain("Aprobar devolución", Html());
            Assert.DoesNotContain("Rechazar devolución", Html());

            navigation.NavigateTo($"/mi-semana?aviso={pendingNotice.Id}");
            Field("Devolución", $"#{pendingReturn.Id}");
            Field("Horas de devolución", "2 h");
            Assert.Contains("Aprobar devolución", Html());
            await renderer.ClickAsync(renderer.AbsenceDialogOf(week), "✕");
            Assert.DoesNotContain("Detalle de devolución", Html());
            Assert.Contains(monday.AddDays(14).ToString("ddd d MMM", date), Html());

            navigation.NavigateTo($"/mi-semana?aviso={foreignNotice.Id}");
            Assert.Contains("Ya no disponible", Html());
            Assert.DoesNotContain("Solicitante</dt>", Html());
            navigation.NavigateTo($"/mi-semana?aviso={activityNotice.Id}");
            Assert.Contains("Ya no disponible", Html());
            Assert.DoesNotContain("Solicitante</dt>", Html());
            navigation.NavigateTo("/mi-semana?aviso=incorrecto");
            Assert.Contains("Ya no disponible", Html());
            Assert.DoesNotContain("Solicitante</dt>", Html());
        });

        await using var readback = await fixture.Factory.CreateDbContextAsync();
        Assert.Null((await readback.People.SingleAsync(person => person.Id == 1)).DefaultWeekPersonId);
        Assert.All(await readback.Notifications.ToListAsync(), notification => Assert.Null(notification.ReadAtUtc));
        Assert.Equal(AbsenceStatus.Pending, (await readback.AbsenceReturns.SingleAsync(item => item.Id == pendingReturn.Id)).Status);

        static WeekAbsence Absence(DateOnly date, AbsenceStatus status, decimal hours, Guid groupId) =>
            new() { PersonId = 2, Type = AbsenceType.Unpaid, Date = date, Status = status,
                Hours = hours, RemainingHours = hours, RequestGroupId = groupId };

        static Notification Notice(int recipientId, NotificationKind kind, int targetId) =>
            new() { RecipientId = recipientId, Kind = kind, TargetId = targetId, CreatedAtUtc = DateTime.UtcNow };
    }

    [Fact]
    public async Task Notice_for_another_person_keeps_their_week_read_only_after_the_viewer_becomes_an_administrator()
    {
        await using var fixture = await Fixture.CreateAsync();
        long noticeId;
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var viewer = await db.People.SingleAsync(person => person.Id == 1);
            viewer.Role = PersonRole.User;
            var absence = new WeekAbsence { PersonId = 2, Type = AbsenceType.Unpaid, Date = DefaultWeekPreferenceTests.Monday,
                Status = AbsenceStatus.Pending, Hours = 2, RemainingHours = 2, RequestGroupId = Guid.NewGuid() };
            db.WeekAbsences.Add(absence);
            await db.SaveChangesAsync();
            var notice = new Notification { RecipientId = 1, Kind = NotificationKind.AbsenceRequested, TargetId = absence.Id,
                CreatedAtUtc = DateTime.UtcNow };
            db.Notifications.Add(notice);
            await db.SaveChangesAsync();
            noticeId = notice.Id;
        }

        var navigation = new NoticeNavigation("/mi-semana");
        var services = Services(fixture).AddSingleton<NavigationManager>(navigation).AddSupplyValueFromQueryProvider();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.BeginRenderingComponent(renderer.CreateWeek(), ParameterView.Empty);
            await page.QuiescenceTask;
            Assert.Contains("id=\"week-request-absence\"", page.ToHtmlString());

            await using var db = await fixture.Factory.CreateDbContextAsync();
            var viewer = await db.People.SingleAsync(person => person.Id == 1);
            viewer.Role = PersonRole.Admin;
            await db.SaveChangesAsync();

            navigation.NavigateTo($"/mi-semana?aviso={noticeId}");
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Actividades en solo lectura", html);
            Assert.Contains("Aprobar ausencia", html);
            Assert.DoesNotContain("id=\"week-request-absence\"", html);
            Assert.DoesNotContain("id=\"week-new-personal\"", html);
        });
    }

    private static IServiceCollection Services(Fixture fixture) =>
        new ServiceCollection().AddLogging().AddMemoryCache().AddSingleton(fixture.Factory).AddSingleton<AuthenticationStateProvider, AdminSession>()
            .AddScoped<WorkAccess>().AddScoped<WeeklyPlanService>().AddScoped<UserPreferencesService>().AddScoped<ActivityService>()
            .AddScoped<TemplateService>().AddScoped<WorkRecordService>().AddScoped<AccordionSessions>().AddScoped<NotificationService>()
            .AddScoped<WeeklyAbsenceService>().AddScoped<PersonalActivityService>().AddScoped<LeaveDayService>().AddSingleton<IJSRuntime, StaticJs>();

    private sealed class NoticeNavigation : NavigationManager
    {
        public NoticeNavigation(string path) => Initialize("https://pm.invalid/", "https://pm.invalid" + path);

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }

    private sealed class AdminSession : AuthenticationStateProvider
    {
        private TaskCompletionSource? pause;
        private bool first = true;

        public void PauseInitialRead() => pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ResumeInitialRead() => pause?.SetResult();

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            if (first)
            {
                first = false;
                if (pause is not null) await pause.Task;
            }
            return new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("PersonId", "1"), new Claim("auth_source", "selector")], "Synthetic")));
        }
    }
}
