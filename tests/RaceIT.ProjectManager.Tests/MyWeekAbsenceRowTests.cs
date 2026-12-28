using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Components.Forms;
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
            Assert.Contains("aria-label=\"Nueva actividad\"", html);
            Assert.DoesNotContain("Generar desde plantilla", html);
            Assert.Contains("Ocupado", html);
            Assert.DoesNotContain("Título privado", html);
            Assert.DoesNotContain("Descripción privada", html);
        });
    }

    [Fact]
    public async Task Week_renders_distinct_holiday_markers_for_workdays_and_days_without_jornada()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        var today = WeeklyAbsenceService.ColoradoToday;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var sunday = monday.AddDays(6);
        await fixture.Holidays(1).RegisterAsync(monday, "Fiesta de prueba");
        await fixture.Holidays(1).RegisterAsync(sunday, "Festivo del domingo");
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,1,'08.00')");
            db.WeekAbsences.Add(new WeekAbsence { PersonId = 2, Date = monday, Type = AbsenceType.Vacation,
                Status = AbsenceStatus.Pending, Hours = 3m, RemainingHours = 3m });
            await db.SaveChangesAsync();
        }

        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.BeginRenderingComponent(renderer.CreateWeek(), ParameterView.Empty);
            await page.QuiescenceTask;
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Equal(2, Regex.Matches(html, "class=\"holiday-card\"[^>]*>\\s*<svg").Count);
            Assert.Contains("Fiesta de prueba", html);
            Assert.Contains("Festivo del domingo", html);
            Assert.Contains(FormattableString.Invariant($"data-date=\"{sunday:yyyy-MM-dd}\""), html);
            Assert.Contains("absence-card vacation", html);
            var visibleHtml = Regex.Replace(html, "<!--[\\s\\S]*?-->", "");
            var available = Regex.Match(visibleHtml, "Disponibles</span>\\s*<strong[^>]*>([^<]+)</strong>");
            Assert.Equal("22 h", available.Groups[1].Value);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Administrator_creates_for_the_visible_week_owner_and_the_result_can_be_added_from_the_pool(bool withProject)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var project = new Project { Name = "Proyecto del administrador", PersonId = 1 };
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            var context = Regex.Match(page.ToHtmlString(), "data-week-version=\"[^\"]+\"").Value;
            Assert.NotEmpty(context);
            await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
            var modal = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Responsable: Otro usuario", modal);
            Assert.DoesNotContain("Responsable (opcional)", modal);
            Assert.Contains("Proyecto del administrador", modal);
            Assert.Contains("Sin proyecto (tarea suelta)", modal);

            var form = renderer.ActivityFormOf(week);
            var input = renderer.ActivityInputOf(form);
            input.Title = "Actividad nueva para la semana consultada";
            input.Description = "Detalle del alta contextual";
            input.CurrentEstimateHours = 2.5m;
            input.ProjectId = withProject ? project.Id : null;
            input.PersonId = 3;
            await renderer.SubmitAsync(form);

            var saved = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.DoesNotContain("id=\"create-activity-title\"", saved);
            Assert.Contains(context, saved);
            Assert.Contains(input.Title, saved);
        });

        var activity = await db.Activities.AsNoTracking().SingleAsync(item => item.Title == "Actividad nueva para la semana consultada");
        Assert.Equal(2, activity.PersonId);
        Assert.Equal(withProject ? project.Id : (int?)null, activity.ProjectId);
        Assert.Equal("Detalle del alta contextual", activity.Description);
        Assert.Equal(2.5m, activity.CurrentEstimateHours);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.False(await db.PlanBlocks.AnyAsync(block => block.ActivityId == activity.Id));
        Assert.False(await db.WorkRecords.AnyAsync(record => record.ActivityId == activity.Id));
        var notice = await db.Notifications.SingleAsync(item => item.Kind == NotificationKind.ActivityAssigned && item.TargetId == activity.Id);
        Assert.Equal(2, notice.RecipientId);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        await fixture.Plan(1).AddFromPoolOnDayAsync(activity.Id, monday, 0, new(monday), targetPersonId: 2);
        var block = Assert.Single((await fixture.Plan(2).GetWeekAsync(monday)).Layout.Blocks, item => item.ActivityId == activity.Id);
        Assert.Equal((monday, 2.5m), (block.ScheduledDate, block.PlannedHours));
        Assert.False(await db.WorkRecords.AnyAsync(record => record.ActivityId == activity.Id));
    }

    [Theory]
    [InlineData("abrir como usuario", "No puedes crear actividades para esta semana")]
    [InlineData("administrador degradado", "No puedes crear actividades para esta semana")]
    [InlineData("administrador inactivo", "No puedes crear actividades para esta semana")]
    [InlineData("titular promovido", "No puedes consultar la semana de otro administrador")]
    [InlineData("titular inactivo", "Selecciona un usuario activo")]
    public async Task Foreign_week_creation_revalidates_access_when_opening_and_saving(string change, string message)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            var opening = change == "abrir como usuario";
            ActivityForm? form = null;
            if (!opening)
            {
                await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
                form = renderer.ActivityFormOf(week);
                renderer.ActivityInputOf(form).Title = "Alta rechazada";
            }

            await using var db = await fixture.Factory.CreateDbContextAsync();
            var actor = await db.People.SingleAsync(person => person.Id == 1);
            var owner = await db.People.SingleAsync(person => person.Id == 2);
            switch (change)
            {
                case "abrir como usuario" or "administrador degradado": actor.Role = PersonRole.User; break;
                case "administrador inactivo": actor.IsActive = false; break;
                case "titular promovido": owner.Role = PersonRole.Admin; break;
                case "titular inactivo": owner.IsActive = false; break;
            }
            await db.SaveChangesAsync();

            if (opening) await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
            else await renderer.SubmitAsync(form!);
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains(message, html);
            Assert.Equal(!opening, html.Contains("id=\"create-activity-title\"", StringComparison.Ordinal));
            Assert.False(await db.Activities.AnyAsync(activity => activity.Title == "Alta rechazada"));
        });
    }

    [Fact]
    public async Task Week_creation_uses_the_submitted_fields_if_the_form_changes_while_saving()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        var session = new AdminSession();
        var services = Services(fixture).AddSingleton<AuthenticationStateProvider>(session);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
            var form = renderer.ActivityFormOf(week);
            var draft = renderer.ActivityInputOf(form);
            draft.Title = "Título enviado";
            draft.Description = "Descripción enviada";
            draft.CurrentEstimateHours = 2.5m;

            session.PauseRead();
            var saving = renderer.SubmitAsync(form);
            try
            {
                Assert.False(saving.IsCompleted);
                draft.Title = "Título posterior";
                draft.Description = "Descripción posterior";
                draft.CurrentEstimateHours = 1m;
                draft.ProjectId = int.MaxValue;
            }
            finally { session.ResumeRead(); }
            await saving;
            Assert.Contains("Título enviado", WebUtility.HtmlDecode(page.ToHtmlString()));
        });

        await using var db = await fixture.Factory.CreateDbContextAsync();
        var saved = await db.Activities.AsNoTracking().SingleAsync(activity => activity.Title == "Título enviado");
        Assert.Equal(2, saved.PersonId);
        Assert.Equal("Descripción enviada", saved.Description);
        Assert.Equal(2.5m, saved.CurrentEstimateHours);
        Assert.Null(saved.ProjectId);
    }

    [Fact]
    public async Task Notice_changing_the_week_discards_the_open_draft_and_rejects_a_late_submit()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Preferences(1).SaveWeekPreferenceAsync(2);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var noticeDate = DateOnly.FromDateTime(DateTime.Today).AddDays(14);
        var absence = new WeekAbsence { PersonId = 2, Type = AbsenceType.Unpaid, Status = AbsenceStatus.Pending,
            RequestGroupId = Guid.NewGuid(), Date = noticeDate, Hours = 1, RemainingHours = 1 };
        db.WeekAbsences.Add(absence);
        await db.SaveChangesAsync();
        var notice = new Notification { RecipientId = 1, Kind = NotificationKind.AbsenceRequested, TargetId = absence.Id,
            CreatedAtUtc = DateTime.UtcNow };
        db.Notifications.Add(notice);
        await db.SaveChangesAsync();

        var navigation = new NoticeNavigation("/mi-semana");
        var services = Services(fixture).AddSingleton<NavigationManager>(navigation).AddSupplyValueFromQueryProvider();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
            var form = renderer.ActivityFormOf(week);
            var draft = renderer.ActivityInputOf(form);
            draft.Title = "Borrador que debe descartarse";
            var submit = form.CreateInWeek!;

            navigation.NavigateTo($"/mi-semana?aviso={notice.Id}");
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.DoesNotContain("id=\"create-activity-title\"", html);
            Assert.Contains("Aprobar ausencia", html);
            Assert.Contains(noticeDate.ToString("ddd d MMM", System.Globalization.CultureInfo.GetCultureInfo("es-MX")), html);
            await Assert.ThrowsAsync<InvalidOperationException>(() => submit(draft));
            Assert.False(await db.Activities.AnyAsync(activity => activity.Title == draft.Title));
        });
    }

    [Fact]
    public async Task Own_week_creation_keeps_its_project_scope_and_current_person()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var own = new Project { Name = "Proyecto propio", PersonId = 1 };
        var other = new Project { Name = "Proyecto ajeno", PersonId = 2 };
        db.Projects.AddRange(own, other);
        await db.SaveChangesAsync();

        await using var provider = Services(fixture).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            await page.QuiescenceTask;
            await renderer.ClickAccessibleAsync(week, "Nueva actividad", 0);
            var html = WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Proyecto propio", html);
            Assert.DoesNotContain("Proyecto ajeno", html);
            var form = renderer.ActivityFormOf(week);
            var input = renderer.ActivityInputOf(form);
            input.Title = "Alta en semana propia";
            input.PersonId = 2;
            input.ProjectId = other.Id;
            await renderer.SubmitAsync(form);
            Assert.Contains("Selecciona un proyecto disponible para ti.", WebUtility.HtmlDecode(page.ToHtmlString()));
            Assert.False(await db.Activities.AnyAsync(activity => activity.Title == input.Title));

            input.ProjectId = own.Id;
            await renderer.SubmitAsync(form);
            Assert.Contains(input.Title, WebUtility.HtmlDecode(page.ToHtmlString()));
            var saved = await db.Activities.AsNoTracking().SingleAsync(activity => activity.Title == input.Title);
            Assert.Equal((1, own.Id), (saved.PersonId, saved.ProjectId));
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
        session.PauseRead();
        var services = Services(fixture).AddSingleton<AuthenticationStateProvider>(session)
            .AddSingleton<NavigationManager>(navigation).AddSupplyValueFromQueryProvider();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var week = renderer.CreateWeek();
            var page = renderer.BeginRenderingComponent(week, ParameterView.Empty);
            navigation.NavigateTo($"/mi-semana?aviso={absenceNotice.Id}");
            session.ResumeRead();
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
            .AddScoped<ProjectService>().AddScoped<PersonService>()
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

        public void PauseRead() => pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ResumeRead()
        {
            var pending = pause;
            pause = null;
            pending?.SetResult();
        }

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            if (pause is { } pending) await pending.Task;
            return new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("PersonId", "1"), new Claim("auth_source", "selector")], "Synthetic")));
        }
    }
}
