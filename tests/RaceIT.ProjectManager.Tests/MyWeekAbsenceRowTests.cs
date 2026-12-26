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
    public async Task Administrator_sees_the_selected_owners_pool_and_anonymous_personal_periods()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        var monday = DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7));
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.Activities.AddRange(
                new Activity { PersonId = 1, Title = "Actividad del administrador", CurrentEstimateHours = 2m },
                new Activity { PersonId = 2, Title = "Actividad disponible del titular", CurrentEstimateHours = 3m });
            db.PersonalActivities.Add(new PersonalActivity
            {
                PersonId = 2, Title = "Título privado", Description = "Descripción privada",
                Start = monday.AddHours(9), End = monday.AddHours(10)
            });
            await db.SaveChangesAsync();
        }

        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.BeginRenderingComponent(renderer.CreateWeek(), ParameterView.Empty);
            await page.QuiescenceTask;
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Actividades disponibles", html);
            Assert.Contains("Actividad disponible del titular", html);
            Assert.Contains("draggable=\"true\"", html);
            Assert.DoesNotContain("Actividad del administrador", html);
            Assert.DoesNotContain("Nueva actividad", html);
            Assert.DoesNotContain("Generar desde plantilla", html);
            Assert.Contains("Ocupado", html);
            Assert.DoesNotContain("Título privado", html);
            Assert.DoesNotContain("Descripción privada", html);
        });
    }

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
    [InlineData(AbsenceType.Vacation)]
    [InlineData(AbsenceType.Compensatory)]
    [InlineData(AbsenceType.Sick)]
    [InlineData(AbsenceType.Unpaid)]
    public async Task Timeline_columns_keep_request_identity_visible_dates_and_individual_block_actions(AbsenceType type)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var request = Guid.NewGuid();
        var single = new WeekAbsence { PersonId = 2, Type = type, Date = monday, Hours = 3, RemainingHours = 3 };
        var blocks = new[] { 0, 1, 2, 3, 4, 5, 7, 9, 14 }.Select(offset =>
        {
            var hours = offset == 9 ? 4 : offset is 0 or 5 ? 5 : 8;
            return new WeekAbsence { PersonId = 2, Type = type, RequestGroupId = request, Date = monday.AddDays(offset),
                Hours = hours, RemainingHours = hours, Status = AbsenceStatus.Approved,
                ScheduledStartMinutes = offset == 9 ? 240 : null };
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
            string Day(DateOnly date) => Assert.Single(Html().Split("class=\"timeline-day ", StringSplitOptions.None).Skip(1),
                column => column.Contains(FormattableString.Invariant($"data-date=\"{date:yyyy-MM-dd}\"")));
            static int[] Ids(string row) => Regex.Matches(row, "id=\"week-absence-([0-9]+)\"")
                .Select(match => int.Parse(match.Groups[1].Value)).ToArray();

            Assert.Equal(7, Ids(Html()).Length);
            Assert.Contains(single.Id, Ids(Day(monday)));
            Assert.Contains("--absence-track:0", Day(monday));
            Assert.Contains("--absence-track:1", Day(monday));
            foreach (var block in blocks.Take(6))
            {
                var lane = Day(block.Date);
                Assert.Contains(block.Id, Ids(lane));
                Assert.Contains($"data-request-group=\"{request}\"", lane);
                Assert.Contains(">Aprobada</span>", lane);
                Assert.Contains($"Solicitud #{blocks[0].Id}", lane);
                Assert.Contains("draggable=\"false\"", lane);
            }
            Assert.DoesNotContain("absence-strip", Html());

            await renderer.ClickAsync(week, "Siguiente →");
            Assert.Equal(new[] { blocks[6].Id }, Ids(Day(monday.AddDays(7))));
            Assert.Empty(Ids(Day(monday.AddDays(8))));
            Assert.Equal(new[] { blocks[7].Id }, Ids(Day(monday.AddDays(9))));
            Assert.Contains("top:352px;height:352px", Day(monday.AddDays(9)));
            Assert.Contains("4 h–8 h acumuladas", Day(monday.AddDays(9)));
            Assert.Single(Regex.Matches(Html(), "class=\"return-mark\""));
            await renderer.ClickAsync(week, "Siguiente →");
            Assert.Equal(new[] { blocks[8].Id }, Ids(Html()));
            await renderer.ClickAsync(week, "Siguiente →");
            Assert.Empty(Ids(Html()));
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
            absenceNotice = Notice(1, NotificationKind.AbsenceRejected, rejected.Id);
            returnNotice = Notice(1, NotificationKind.ReturnRejected, olderReturn.Id);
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
            Assert.Contains("Actividades disponibles", Html());
            Assert.DoesNotContain("id=\"week-request-absence\"", Html());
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
    public async Task Notice_for_another_person_keeps_personal_actions_owner_only_after_the_viewer_becomes_an_administrator()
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
            Assert.Contains("Actividades disponibles", html);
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
