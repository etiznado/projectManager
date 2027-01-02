using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RaceIT.ProjectManager.Components.Layout;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class NotificationTests
{
    private const int Admin = 1, Ana = 2, Bruno = 3, Clara = 4;
    private static readonly DateOnly Monday = new(2026, 12, 14);

    [Theory]
    [InlineData(null, 15)]
    [InlineData("3", 3)]
    [InlineData("0", null)]
    public void Recent_retention_keeps_the_instance_value_when_the_synthetic_profile_replaces_configuration(
        string? configuredDays, int? expectedDays)
    {
        var configuration = new ConfigurationManager();
        if (configuredDays is not null)
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:RecentDays"] = configuredDays });
        var services = new ServiceCollection();
        NotificationOptions.Register(services, configuration);
        configuration.Sources.Clear();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<NotificationOptions>>();
        if (expectedDays is { } days) Assert.Equal(days, options.Value.RecentDays);
        else Assert.Throws<OptionsValidationException>(() => options.Value);
    }

    [Theory]
    [InlineData(null, 15, false)]
    [InlineData(null, 15, true)]
    [InlineData(3, 3, false)]
    [InlineData(3, 3, true)]
    public async Task Informational_notice_expires_at_the_configured_boundary_without_renewal_or_deletion(
        int? configuredDays, int retentionDays, bool hideFirst)
    {
        await using var fixture = await Fixture.CreateAsync();
        var clock = new NoticeClock();
        var expiryOptions = configuredDays is int days ? Options.Create(new NotificationOptions { RecentDays = days }) : null;
        var owner = fixture.Inbox(Ana, clock, expiryOptions);
        var straggler = fixture.Inbox(Bruno, clock, expiryOptions);
        var activity = await new ActivityService(fixture, fixture.Access(Admin))
            .CreateAsync(new() { Title = "Actividad de prueba", PersonId = Ana });
        var notice = Assert.Single((await owner.ListAsync()).Items);
        Assert.True(notice.CanHide);
        Assert.Equal(1, await owner.CountAsync());
        Assert.False(await straggler.HideAsync(notice.Id));
        Assert.Null(await straggler.OpenAsync(notice.Id));

        var firstExit = clock.GetUtcNow();
        var link = $"/avisos/{notice.Id}";
        if (hideFirst) Assert.True(await owner.HideAsync(notice.Id));
        else Assert.Equal(link, await owner.OpenAsync(notice.Id));
        Assert.Empty((await owner.ListAsync()).Items);
        Assert.Equal(0, await owner.CountAsync());
        Assert.False(await owner.HideAsync(notice.Id));

        var item = Assert.Single((await owner.ListRecentAsync()).Items);
        Assert.False(item.CanHide);
        Assert.Equal(!hideFirst, item.IsRead);
        Assert.Empty((await straggler.ListRecentAsync()).Items);
        clock.Now = firstExit.AddDays(1);
        await owner.MarkAllReadAsync();
        Assert.Equal(!hideFirst, Assert.Single((await owner.ListRecentAsync()).Items).IsRead);
        Assert.Equal(link, await owner.OpenAsync(notice.Id));

        clock.Now = firstExit.AddDays(retentionDays).AddTicks(-1);
        Assert.Equal(notice.Id, Assert.Single((await owner.ListRecentAsync()).Items).Id);
        clock.Now = firstExit.AddDays(retentionDays);
        Assert.Empty((await owner.ListRecentAsync()).Items);
        Assert.Empty((await owner.ListAsync()).Items);
        Assert.Equal(0, await owner.CountAsync());
        Assert.Equal(activity.Id, (await owner.FindTargetAsync(notice.Id))!.ResourceId);
        Assert.Equal(link, await owner.OpenAsync(notice.Id));
        await using var db = fixture.CreateDbContext();
        var stored = await db.Notifications.SingleAsync(x => x.Id == notice.Id);
        Assert.Equal(hideFirst ? firstExit.UtcDateTime : null, stored.HiddenAtUtc);
        Assert.Equal(hideFirst ? firstExit.AddDays(1).UtcDateTime : firstExit.UtcDateTime, stored.ReadAtUtc);
    }

    [Fact]
    public async Task Recent_paging_filters_expired_and_never_opened_items_before_applying_cursor_and_limit()
    {
        await using var fixture = await Fixture.CreateAsync();
        var activity = await new ActivityService(fixture, fixture.Access(Admin))
            .CreateAsync(new() { Title = "Actividad con avisos", PersonId = Ana });
        var clock = new NoticeClock();
        var owner = fixture.Inbox(Ana, clock);
        var notice = Assert.Single((await owner.ListAsync()).Items);
        Assert.True(await owner.HideAsync(notice.Id));
        await using (var db = fixture.CreateDbContext())
        {
            var now = clock.GetUtcNow().UtcDateTime;
            for (var i = 0; i < 21; i++)
            {
                db.Notifications.Add(new() { RecipientId = Ana, Kind = NotificationKind.ActivityAssigned, TargetId = activity.Id,
                    CreatedAtUtc = now, ReadAtUtc = now.AddDays(-15) });
                db.Notifications.Add(new() { RecipientId = Ana, Kind = NotificationKind.ActivityAssigned, TargetId = activity.Id,
                    CreatedAtUtc = now });
            }
            await db.SaveChangesAsync();
        }

        var recent = await owner.ListRecentAsync();
        Assert.Equal(notice.Id, Assert.Single(recent.Items).Id);
        Assert.Null(recent.MoreBefore);
        var main = await owner.ListAsync();
        Assert.Equal(20, main.Items.Count);
        Assert.NotNull(main.MoreBefore);
        Assert.True(Assert.Single((await owner.ListAsync(main.MoreBefore)).Items).CanHide);
        Assert.Equal(21, await owner.CountAsync());
    }

    [Fact]
    public async Task Bell_can_hide_a_notice_and_mark_remaining_notices_as_read_without_navigating()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assign = new ActivityService(fixture, fixture.Access(Admin));
        await assign.CreateAsync(new() { Title = "Proyecto uno", PersonId = Ana });
        await assign.CreateAsync(new() { Title = "Proyecto dos", PersonId = Ana });
        await assign.CreateAsync(new() { Title = "Proyecto para ocultar", PersonId = Ana });
        var inbox = fixture.Inbox(Ana);
        var original = (await inbox.ListAsync()).Items;
        var noticeNavigation = new BellNavigation();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(inbox)
            .AddSingleton<NavigationManager>(noticeNavigation).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var bell = renderer.CreateBell();
            var page = renderer.BeginRenderingComponent(bell,
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(NotificationBell.Open)] = true }));
            await page.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(page.ToHtmlString());

            Assert.Equal(3, Regex.Matches(Html(), "aria-label=\"Ocultar\"").Count);
            Assert.Matches("""</button>\s*<button[^>]*aria-label="Ocultar"[^>]*>""", Html());
            await renderer.ClickAccessibleAsync(bell, "Ocultar", 0);
            Assert.DoesNotContain("Proyecto para ocultar", Html());
            Assert.Equal("/initiatives", new Uri(noticeNavigation.Uri).AbsolutePath);
            Assert.Equal(2, await inbox.CountAsync());
            await renderer.ClickAsync(bell, "Marcar todas como leídas");
            Assert.Contains("Sin notificaciones.", Html());
            Assert.Equal("/initiatives", new Uri(noticeNavigation.Uri).AbsolutePath);
            Assert.Equal(0, await inbox.CountAsync());
            await renderer.ClickAsync(bell, "Recientes");
            Assert.Contains("Proyecto para ocultar", Html());
            Assert.Contains("Proyecto uno", Html());
            Assert.Contains("Proyecto dos", Html());
            Assert.DoesNotContain("aria-label=\"Ocultar\"", Html());
            Assert.DoesNotContain("Marcar todas como leídas", Html());
            await renderer.ClickAsync(bell, "Actividad asignada · Proyecto para ocultar");
            Assert.Equal($"/avisos/{original[0].Id}", new Uri(noticeNavigation.Uri).PathAndQuery);
        });
        var recent = (await inbox.ListRecentAsync()).Items;
        Assert.Equal(original.Select(item => item.Id), recent.Select(item => item.Id));
        Assert.All(recent, item => Assert.True(item.IsRead));
        await using var db = fixture.CreateDbContext();
        Assert.NotNull((await db.Notifications.SingleAsync(x => x.Id == original[0].Id)).HiddenAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bell_buttons_open_read_and_unread_requests_from_initiatives_and_allow_paging(bool startWithReadAbsence)
    {
        await using var fixture = await Fixture.CreateAsync();
        var approved = new WeekAbsence
        {
            PersonId = Ana, Date = Monday.AddDays(1), Type = AbsenceType.Unpaid, Hours = 2,
            RemainingHours = 2, Status = AbsenceStatus.Approved
        };
        await using (var db = fixture.CreateDbContext())
        {
            var previousActivity = new Activity { PersonId = Admin, Title = "Trabajo anterior" };
            db.AddRange(approved, previousActivity);
            await db.SaveChangesAsync();
            db.Notifications.AddRange(Enumerable.Range(0, 19).Select(_ => new Notification
            {
                RecipientId = Admin, Kind = NotificationKind.ActivityAssigned, TargetId = previousActivity.Id,
                CreatedAtUtc = DateTime.UtcNow, ReadAtUtc = DateTime.UtcNow
            }));
            await db.SaveChangesAsync();
        }
        var requester = new WeeklyAbsenceService(fixture, fixture.Access(Ana));
        await requester.RequestAsync(Monday, AbsenceType.Unpaid, 2);
        await requester.RequestReturnAsync(approved.Id, 1);
        var inbox = fixture.Inbox(Admin);
        const string absenceLabel = "Solicitud de ausencia · Ana";
        const string returnLabel = "Solicitud de devolución · Ana";
        var items = (await inbox.ListAsync()).Items;
        var absence = Assert.Single(items, item => item.Text == absenceLabel);
        var refund = Assert.Single(items, item => item.Text == returnLabel);
        await inbox.OpenAsync(startWithReadAbsence ? absence.Id : refund.Id);
        var noticeNavigation = new BellNavigation();
        await using var provider = new ServiceCollection().AddLogging().AddSingleton(inbox)
            .AddSingleton<NavigationManager>(noticeNavigation).BuildServiceProvider();
        await using var renderer = new DialogRenderer(provider);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var bell = renderer.CreateBell();
            var page = renderer.BeginRenderingComponent(bell,
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(NotificationBell.Open)] = true }));
            await page.QuiescenceTask;
            string Html() => WebUtility.HtmlDecode(page.ToHtmlString());
            Match EnabledButton(string label)
            {
                var button = Assert.Single(Regex.Matches(Html(), @"<button\b(?<attributes>[^>]*)>(?<text>.*?)</button>", RegexOptions.Singleline),
                    match => match.Groups["text"].Value.Contains(label, StringComparison.Ordinal));
                Assert.DoesNotMatch(@"\bdisabled\b", button.Groups["attributes"].Value);
                return button;
            }

            Assert.Contains(startWithReadAbsence ? "Leída" : "Sin leer", EnabledButton(absenceLabel).Value);
            Assert.Contains(startWithReadAbsence ? "Sin leer" : "Leída", EnabledButton(returnLabel).Value);
            Assert.DoesNotContain("aria-label=\"Ocultar\"", Html());
            Assert.DoesNotContain(">Recientes</button>", Html());
            EnabledButton("Cargar más");
            await renderer.ClickAsync(bell, "Cargar más");
            Assert.DoesNotContain("Cargar más", Html());

            await renderer.ClickAsync(bell, absenceLabel);
            Assert.Equal($"/mi-semana?aviso={absence.Id}", new Uri(noticeNavigation.Uri).PathAndQuery);
            noticeNavigation.NavigateTo("/initiatives");
            await renderer.ClickAsync(bell, returnLabel);
            Assert.Equal($"/mi-semana?aviso={refund.Id}", new Uri(noticeNavigation.Uri).PathAndQuery);
        });

        Assert.Equal(0, await inbox.CountAsync());
        var absenceTarget = Assert.IsType<NotificationService.RequestDetails>((await inbox.FindTargetAsync(absence.Id))?.Request);
        Assert.Equal(AbsenceStatus.Pending, Assert.Single(absenceTarget.Days).Status);
        var returnTarget = Assert.IsType<NotificationService.RequestDetails>((await inbox.FindTargetAsync(refund.Id))?.Request);
        Assert.Equal(approved.Id, returnTarget.BlockId);
        Assert.Equal(AbsenceStatus.Pending, returnTarget.Return!.Status);
    }

    [Fact]
    public async Task Opening_and_marking_notifications_are_private_and_independent_of_request_resolution()
    {
        await using var fixture = await Fixture.CreateAsync();
        var requester = new WeeklyAbsenceService(fixture, fixture.Access(Ana));
        await requester.RequestAsync(AbsenceType.Unpaid, new Dictionary<DateOnly, decimal>
        {
            [Monday] = 2, [Monday.AddDays(1)] = 1
        });
        var admin = fixture.Inbox(Admin);
        var pending = Assert.Single((await admin.ListAsync()).Items);
        Assert.False(pending.IsRead);
        Assert.Equal(1, await admin.CountAsync());

        var stranger = fixture.Inbox(Bruno);
        Assert.Empty((await stranger.ListAsync()).Items);
        Assert.Null(await stranger.OpenAsync(pending.Id));
        Assert.Null(await stranger.FindTargetAsync(pending.Id));
        await stranger.MarkAllReadAsync();
        Assert.Equal(1, await admin.CountAsync());
        Assert.Equal(0, await fixture.Inbox(Ana).CountAsync());

        Assert.Equal($"/mi-semana?aviso={pending.Id}", await admin.OpenAsync(pending.Id));
        Assert.Equal(0, await admin.CountAsync());
        var details = Assert.IsType<NotificationService.RequestDetails>((await admin.FindTargetAsync(pending.Id))?.Request);
        Assert.Equal(Ana, details.PersonId);
        Assert.Equal("Ana", details.Requester);
        Assert.True(details.CanDecide);
        Assert.Equal(new[] { 2m, 1m }, details.Days.Select(day => day.Hours));
        Assert.All(details.Days, day => Assert.Equal(AbsenceStatus.Pending, day.Status));
        await using (var db = fixture.CreateDbContext())
            Assert.Empty(await db.LeaveDayMovements.ToListAsync());

        var administration = new WeeklyAbsenceService(fixture, fixture.Access(Admin));
        await administration.DecideAsync(details.BlockId, approve: false);
        await administration.DecideAsync(details.BlockId, approve: false);
        var ownInbox = fixture.Inbox(Ana);
        var result = Assert.Single((await ownInbox.ListAsync()).Items);
        var resolved = Assert.IsType<NotificationService.RequestDetails>((await ownInbox.FindTargetAsync(result.Id))?.Request);
        Assert.All(resolved.Days, day => Assert.Equal(AbsenceStatus.Rejected, day.Status));
        Assert.False(resolved.CanDecide);
        Assert.False(resolved.CanWithdraw);
        await admin.MarkAllReadAsync();
        Assert.Equal(1, await ownInbox.CountAsync());
        await ownInbox.MarkAllReadAsync();
        Assert.Empty((await ownInbox.ListAsync()).Items);
        Assert.True(Assert.Single((await ownInbox.ListRecentAsync()).Items).IsRead);
    }

    [Theory]
    [InlineData(true, AbsenceStatus.Approved)]
    [InlineData(false, AbsenceStatus.Rejected)]
    public async Task Exact_return_is_located_after_decision_and_opening_keeps_it_pending(bool approve, AbsenceStatus finalStatus)
    {
        await using var fixture = await Fixture.CreateAsync();
        var requester = new WeeklyAbsenceService(fixture, fixture.Access(Ana));
        var administrator = new WeeklyAbsenceService(fixture, fixture.Access(Admin));
        var adminInbox = fixture.Inbox(Admin);
        var ownInbox = fixture.Inbox(Ana);
        await requester.RequestAsync(Monday, AbsenceType.Unpaid, 2);
        var absenceNotice = Assert.Single((await adminInbox.ListAsync()).Items);
        var blockId = (await adminInbox.FindTargetAsync(absenceNotice.Id))!.Request!.BlockId;
        await administrator.DecideAsync(blockId, approve: true);
        var approved = await ownInbox.FindTargetAsync(Assert.Single((await ownInbox.ListAsync()).Items).Id);
        Assert.Equal(AbsenceStatus.Approved, Assert.Single(approved!.Request!.Days).Status);
        await requester.RequestReturnAsync(blockId, 2);

        var notice = (await adminInbox.ListAsync()).Items[0];
        await adminInbox.OpenAsync(notice.Id);
        var pending = (await adminInbox.FindTargetAsync(notice.Id))!.Request!;
        Assert.True(pending.CanDecide);
        Assert.Equal(2m, pending.Return!.Hours);
        Assert.Equal(AbsenceStatus.Pending, pending.Return.Status);

        await administrator.DecideReturnAsync(blockId, pending.Return.Id, approve);
        await administrator.DecideReturnAsync(blockId, pending.Return.Id, approve);
        var decisions = (await ownInbox.ListAsync()).Items;
        Assert.Equal(2, decisions.Count);
        var decision = (await ownInbox.FindTargetAsync(decisions[0].Id))!.Request!;
        Assert.False(decision.CanDecide);
        Assert.Equal(pending.Return.Id, decision.Return!.Id);
        Assert.Equal(finalStatus, decision.Return.Status);
        Assert.Equal(approve ? AbsenceStatus.Returned : AbsenceStatus.Approved, Assert.Single(decision.Days).Status);
    }

    [Fact]
    public async Task Resolved_action_rows_are_filtered_before_paging_and_deleted_targets_remain_generic()
    {
        await using var fixture = await Fixture.CreateAsync();
        var requester = new WeeklyAbsenceService(fixture, fixture.Access(Ana));
        await requester.RequestAsync(Monday, AbsenceType.Unpaid, 2);
        var inbox = fixture.Inbox(Admin);
        var pending = Assert.Single((await inbox.ListAsync()).Items);
        var pendingBlockId = (await inbox.FindTargetAsync(pending.Id))!.Request!.BlockId;
        await using (var db = fixture.CreateDbContext())
        {
            var resolved = new WeekAbsence { PersonId = Ana, Date = Monday.AddDays(1), Type = AbsenceType.Unpaid,
                Hours = 1, RemainingHours = 1, Status = AbsenceStatus.Rejected };
            db.WeekAbsences.Add(resolved);
            await db.SaveChangesAsync();
            db.Notifications.AddRange(Enumerable.Range(0, 21).Select(_ => new Notification
            {
                RecipientId = Admin, Kind = NotificationKind.AbsenceRequested, TargetId = resolved.Id, CreatedAtUtc = DateTime.UtcNow
            }));
            await db.SaveChangesAsync();
        }
        var page = await inbox.ListAsync();
        Assert.Null(page.MoreBefore);
        Assert.Equal(pending.Id, Assert.Single(page.Items).Id);
        Assert.Equal(1, await inbox.CountAsync());

        await using (var db = fixture.CreateDbContext())
            await db.WeekAbsences.Where(block => block.Id == pendingBlockId).ExecuteDeleteAsync();
        Assert.Equal(NotificationService.Unavailable, Assert.Single((await inbox.ListAsync()).Items).Text);
        Assert.Null(await inbox.OpenAsync(pending.Id));
        Assert.Equal(0, await inbox.CountAsync());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Decision_removes_both_administrator_action_notices_and_preserves_the_requester_outcome(bool isReturn, bool approve)
    {
        await using var fixture = await Fixture.CreateAsync();
        var requester = new WeeklyAbsenceService(fixture, fixture.Access(Ana));
        var approved = new WeekAbsence
        {
            PersonId = Ana, Type = AbsenceType.Unpaid, Date = Monday, Hours = 2, RemainingHours = 2, Status = AbsenceStatus.Approved
        };
        await using (var db = fixture.CreateDbContext())
        {
            (await db.People.SingleAsync(person => person.Id == Bruno)).Role = PersonRole.Admin;
            if (isReturn) db.WeekAbsences.Add(approved);
            await db.SaveChangesAsync();
        }
        if (isReturn) await requester.RequestReturnAsync(approved.Id, 1);
        else await requester.RequestAsync(Monday, AbsenceType.Unpaid, 2);
        var first = fixture.Inbox(Admin);
        var second = fixture.Inbox(Bruno);
        var firstNotice = Assert.Single((await first.ListAsync()).Items);
        var secondNotice = Assert.Single((await second.ListAsync()).Items);
        var url = $"/mi-semana?aviso={firstNotice.Id}";
        Assert.Equal(url, await first.OpenAsync(firstNotice.Id));
        Assert.Equal(url, await first.OpenAsync(firstNotice.Id));
        Assert.True(Assert.Single((await first.ListAsync()).Items).IsRead);
        Assert.False(firstNotice.CanHide);
        Assert.False(await first.HideAsync(firstNotice.Id));
        Assert.Empty((await first.ListRecentAsync()).Items);
        Assert.Equal(0, await first.CountAsync());
        Assert.Equal(1, await second.CountAsync());
        var target = (await first.FindTargetAsync(firstNotice.Id))!.Request!;
        Assert.True(target.CanDecide);
        Assert.Equal(AbsenceStatus.Pending, target.Return?.Status ?? Assert.Single(target.Days).Status);

        var administrator = new WeeklyAbsenceService(fixture, fixture.Access(Bruno));
        if (isReturn) await administrator.DecideReturnAsync(target.BlockId, target.Return!.Id, approve);
        else await administrator.DecideAsync(target.BlockId, approve);
        Assert.Empty((await first.ListAsync()).Items);
        Assert.Empty((await second.ListAsync()).Items);
        Assert.Equal(0, await first.CountAsync());
        Assert.Equal(0, await second.CountAsync());
        Assert.Null(await first.OpenAsync(firstNotice.Id));
        Assert.Null(await second.FindTargetAsync(secondNotice.Id));

        var recipient = fixture.Inbox(Ana);
        var outcome = Assert.Single((await recipient.ListAsync()).Items);
        Assert.NotNull(await recipient.OpenAsync(outcome.Id));
        var result = (await recipient.FindTargetAsync(outcome.Id))!.Request!;
        Assert.False(result.CanDecide);
        Assert.Equal(approve ? AbsenceStatus.Approved : AbsenceStatus.Rejected,
            result.Return?.Status ?? Assert.Single(result.Days).Status);

        if (isReturn && !approve)
        {
            await requester.RequestReturnAsync(target.BlockId, 1);
            var next = Assert.Single((await first.ListAsync()).Items);
            Assert.NotEqual(firstNotice.Id, next.Id);
            Assert.NotEqual(target.Return!.Id, (await first.FindTargetAsync(next.Id))!.Request!.Return!.Id);
            Assert.Null(await first.FindTargetAsync(firstNotice.Id));
        }
    }

    [Fact]
    public async Task Leave_credit_notifies_only_its_owner_and_supports_long_movement_ids()
    {
        await using var fixture = await Fixture.CreateAsync();
        var administrator = new LeaveDayService(fixture, fixture.Access(Admin));
        const string creditNote = "Revisión de período\nSegunda línea";
        await using (var db = fixture.CreateDbContext())
        {
            db.LeaveDayMovements.Add(new LeaveDayMovement { Id = int.MaxValue, PersonId = Ana,
                Type = LeaveDayType.Vacation, Direction = LeaveDayDirection.Credit, Days = 2 });
            var inactive = await db.People.SingleAsync(person => person.Id == Clara);
            inactive.IsActive = false;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.RecordMovementAsync(Ana, LeaveDayType.Vacation, LeaveDayDirection.Credit, 0));
        await administrator.RecordMovementAsync(Admin, LeaveDayType.Vacation, LeaveDayDirection.Credit, 5, "Abono propio");
        await administrator.RecordMovementAsync(Clara, LeaveDayType.Vacation, LeaveDayDirection.Credit, 5, "Abono inactivo");
        await administrator.RecordMovementAsync(Ana, LeaveDayType.Vacation, LeaveDayDirection.Used, 1, "Días usados");
        await administrator.RecordMovementAsync(Ana, LeaveDayType.Vacation, LeaveDayDirection.Credit, 5, creditNote);

        var owner = fixture.Inbox(Ana);
        var notice = Assert.Single((await owner.ListAsync()).Items);
        Assert.False(notice.IsRead);
        Assert.Equal("Días a favor · 5 días de Vacaciones", notice.Text);
        Assert.Equal(creditNote, notice.Note);
        Assert.Empty((await fixture.Inbox(Admin).ListAsync()).Items);
        Assert.Null(await fixture.Inbox(Admin).OpenAsync(notice.Id));
        Assert.Null(await fixture.Inbox(Bruno).FindTargetAsync(notice.Id));
        Assert.Equal($"/avisos/{notice.Id}", await owner.OpenAsync(notice.Id));
        var target = (await owner.FindTargetAsync(notice.Id))!;
        var ledger = await new LeaveDayService(fixture, fixture.Access(Ana)).ReadOwnAsync();
        Assert.Equal(6m, ledger.Balances[LeaveDayType.Vacation]);
        Assert.True(target.ResourceId > int.MaxValue);
        Assert.Contains(ledger.Movements, movement => movement.Id == target.ResourceId && movement.Days == 5 && movement.Note == creditNote);
        Assert.Contains(ledger.Movements, movement => movement.Direction == LeaveDayDirection.Used && movement.Note == "Días usados");
        Assert.Equal(new NotificationService.LeaveCreditDetails("Vacaciones", "5 días", creditNote), target.LeaveCredit);
        Assert.Empty((await owner.ListAsync()).Items);
        var recent = Assert.Single((await owner.ListRecentAsync()).Items);
        Assert.True(recent.IsRead);
        Assert.Equal(creditNote, recent.Note);
        await using var verified = fixture.CreateDbContext();
        Assert.Equal(notice.Id, Assert.Single(await verified.Notifications.ToListAsync()).Id);
        Assert.Equal("Abono propio", (await verified.LeaveDayMovements.SingleAsync(movement => movement.PersonId == Admin)).Note);
        Assert.Equal("Abono inactivo", (await verified.LeaveDayMovements.SingleAsync(movement => movement.PersonId == Clara)).Note);
    }

    [Fact]
    public async Task Worked_race_notice_displays_the_note_from_its_credit()
    {
        await using var fixture = await Fixture.CreateAsync();
        var administrator = new LeaveDayService(fixture, fixture.Access(Admin));
        const string note = "Apoyo de fin de semana";
        await administrator.RecordWeekendRaceAsync(Ana, "Carrera sintética", Monday.AddDays(5), note);

        var owner = fixture.Inbox(Ana);
        var item = Assert.Single((await owner.ListAsync()).Items);
        Assert.Equal("Días a favor · 1.5 días de Días pendientes", item.Text);
        Assert.Equal(note, item.Note);
        var detail = Assert.IsType<NotificationService.LeaveCreditDetails>((await owner.FindTargetAsync(item.Id))?.LeaveCredit);
        Assert.Equal(new NotificationService.LeaveCreditDetails("Días pendientes", "1.5 días", note), detail);
    }

    [Fact]
    public async Task Failure_to_store_a_credit_notice_rolls_back_the_manual_credit_or_race()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = fixture.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER BlockCreditNotices BEFORE INSERT ON Notifications
                BEGIN SELECT RAISE(ABORT, 'synthetic notification failure'); END
                """);
        }
        var administrator = new LeaveDayService(fixture, fixture.Access(Admin));
        await Assert.ThrowsAsync<DbUpdateException>(() => administrator.RecordMovementAsync(Ana, LeaveDayType.Sick, LeaveDayDirection.Credit, 5));
        await Assert.ThrowsAsync<DbUpdateException>(() => administrator.RecordWeekendRaceAsync(Ana, "Carrera sintética", Monday.AddDays(5)));
        var ledger = await new LeaveDayService(fixture, fixture.Access(Ana)).ReadOwnAsync();
        Assert.Empty(ledger.Movements);
        Assert.Equal(0, await fixture.Inbox(Ana).CountAsync());
    }

    [Fact]
    public async Task Personal_activity_notices_keep_private_title_and_description_hidden_and_survive_deletion()
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = new PersonalActivityService(fixture, fixture.Access(Ana));
        await owner.CreateAsync(Monday.ToDateTime(new TimeOnly(9, 0)), Monday.ToDateTime(new TimeOnly(10, 0)),
            "Título privado", "Detalle privado");
        var admin = fixture.Inbox(Admin);
        var notice = Assert.Single((await admin.ListAsync()).Items);
        Assert.False(notice.CanHide);
        Assert.False(await admin.HideAsync(notice.Id));
        Assert.Empty((await admin.ListRecentAsync()).Items);
        var target = (await admin.FindTargetAsync(notice.Id))!;
        Assert.Equal("Ocupado", target.Personal!.Title);
        Assert.Null(target.Personal.Description);
        Assert.Null(target.Request);
        Assert.Equal(0, await fixture.Inbox(Ana).CountAsync());
        await owner.RemoveAsync(target.Personal.Id);
        Assert.Equal(NotificationService.Unavailable, Assert.Single((await admin.ListAsync()).Items).Text);
        Assert.Null(await admin.OpenAsync(notice.Id));
        Assert.True(Assert.Single((await admin.ListAsync()).Items).IsRead);
    }

    [Fact]
    public async Task Only_effective_assignment_changes_notify_and_reassignment_revokes_the_old_destination()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ActivityService(fixture, fixture.Access(Admin));
        var activity = await service.CreateAsync(new() { Title = "Actividad recién asignada", PersonId = Ana });
        var ana = fixture.Inbox(Ana);
        var item = Assert.Single((await ana.ListAsync()).Items);
        Assert.Equal(activity.Id, (await ana.FindTargetAsync(item.Id))!.ResourceId);
        Assert.Null(activity.ProjectId);
        Assert.Equal($"/avisos/{item.Id}", await ana.OpenAsync(item.Id));

        await service.UpdateAsync(activity.Id, new() { Title = "Mismo responsable", PersonId = Ana });
        Assert.Single((await ana.ListRecentAsync()).Items);
        await service.UpdateAsync(activity.Id, new() { Title = "Otra persona", PersonId = Bruno });
        Assert.Equal(NotificationService.Unavailable, Assert.Single((await ana.ListRecentAsync()).Items).Text);
        Assert.Null(await ana.FindTargetAsync(item.Id));
        var bruno = fixture.Inbox(Bruno);
        Assert.Equal(activity.Id, (await bruno.FindTargetAsync(Assert.Single((await bruno.ListAsync()).Items).Id))!.ResourceId);
        Assert.Equal(0, await fixture.Inbox(Admin).CountAsync());
    }

    [Fact]
    public async Task Activity_mentions_and_replies_recheck_participants_and_only_notify_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ActivityService(fixture, fixture.Access(Ana));
        var activity = await service.CreateOwnAsync(new() { Title = "Hilo de actividad" });
        var other = await service.CreateOwnAsync(new() { Title = "Otro hilo" });
        var owner = new ActivityCollaborationService(fixture, fixture.Access(Ana));
        var moderator = new ActivityCollaborationService(fixture, fixture.Access(Admin));

        await owner.AddCommentAsync(activity.Id, $"@[Administrador](#{Admin}) @[Ana](#{Ana}) @[Bruno](#{Bruno})",
            [Admin, Admin, Ana, Bruno], null);
        var parent = Assert.Single((await owner.GetAsync(activity.Id)).Comments);
        Assert.Equal(0, await fixture.Inbox(Bruno).CountAsync());
        Assert.Equal(0, await fixture.Inbox(Ana).CountAsync());
        var adminInbox = fixture.Inbox(Admin);
        var mention = Assert.Single((await adminInbox.ListAsync()).Items);
        Assert.Equal(parent.Id, (await adminInbox.FindTargetAsync(mention.Id))!.CommentId);
        await Assert.ThrowsAsync<ArgumentException>(() => moderator.AddCommentAsync(other.Id, "Respuesta", [], parent.Id));

        await moderator.AddCommentAsync(activity.Id, $"@[Ana](#{Ana}) confirmado", [Ana], parent.Id);
        var anaInbox = fixture.Inbox(Ana);
        var reply = Assert.Single((await anaInbox.ListAsync()).Items);
        var chosen = (await anaInbox.FindTargetAsync(reply.Id))!;
        Assert.Equal(activity.Id, chosen.ResourceId);
        Assert.Equal((await owner.GetAsync(activity.Id)).Comments[0].Id, chosen.CommentId);
        Assert.NotEqual(parent.Id, chosen.CommentId);

        await owner.AddCommentAsync(activity.Id, "Sin mención");
        var plain = (await owner.GetAsync(activity.Id)).Comments[0];
        await moderator.AddCommentAsync(activity.Id, "Respuesta sin mención", [], plain.Id);
        Assert.Single((await anaInbox.ListAsync()).Items);
    }

    [Fact]
    public async Task Removing_a_mention_does_not_notify_the_previous_selection_with_the_same_name()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = fixture.CreateDbContext())
            await db.People.Where(x => x.Id == Clara).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Role, PersonRole.Admin).SetProperty(x => x.Name, "Administrador"));

        var activity = await new ActivityService(fixture, fixture.Access(Ana))
            .CreateOwnAsync(new() { Title = "Selección de homónimos" });
        var comments = new ActivityCollaborationService(fixture, fixture.Access(Ana));

        await comments.AddCommentAsync(activity.Id, $"@[Administrador](#{Clara}) puede responder", [Admin, Clara], null);

        Assert.Equal(0, await fixture.Inbox(Admin).CountAsync());
        Assert.Equal(1, await fixture.Inbox(Clara).CountAsync());
        Assert.Equal("@Administrador puede responder", Assert.Single((await comments.GetAsync(activity.Id)).Comments).Body);
    }

    [Fact]
    public async Task Radar_notifies_members_only_and_archiving_makes_the_exact_comment_unavailable()
    {
        await using var fixture = await Fixture.CreateAsync();
        int frontId;
        await using (var db = fixture.CreateDbContext())
        {
            var front = new OpenFront { Title = "Hilo privado", PersonId = Ana };
            db.OpenFronts.Add(front);
            await db.SaveChangesAsync();
            frontId = front.Id;
            db.OpenFrontCollaborators.Add(new() { OpenFrontId = frontId, PersonId = Bruno });
            await db.SaveChangesAsync();
        }
        var radar = new OpenFrontService(fixture);
        var ana = await fixture.Access(Ana).UserAsync();
        var bruno = await fixture.Access(Bruno).UserAsync();
        var parent = await radar.AddCommentAsync(ana, frontId, $"@[Bruno](#{Bruno}) @[Administrador](#{Admin}) @[Clara](#{Clara})",
            [Bruno, Admin, Clara], null);
        Assert.Equal(0, await fixture.Inbox(Admin).CountAsync());
        Assert.Equal(0, await fixture.Inbox(Clara).CountAsync());
        var brunoInbox = fixture.Inbox(Bruno);
        var item = Assert.Single((await brunoInbox.ListAsync()).Items);
        Assert.Equal($"/frentes-abiertos?aviso={item.Id}", await brunoInbox.OpenAsync(item.Id));
        Assert.Equal(parent.Id, (await brunoInbox.FindTargetAsync(item.Id))!.CommentId);

        await radar.AddCommentAsync(bruno, frontId, "Respuesta sin mención nueva", [], parent.Id);
        Assert.Single((await fixture.Inbox(Ana).ListAsync()).Items);
        await using (var db = fixture.CreateDbContext())
            await db.OpenFronts.Where(x => x.Id == frontId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, OpenFrontStatus.Archived));
        Assert.Null(await brunoInbox.FindTargetAsync(item.Id));
        Assert.Equal(NotificationService.Unavailable, Assert.Single((await brunoInbox.ListRecentAsync()).Items).Text);
    }

    private sealed class Fixture(SqliteConnection connection, DbContextOptions<ProjectManagerDbContext> options)
        : IDbContextFactory<ProjectManagerDbContext>, IAsyncDisposable
    {
        public ProjectManagerDbContext CreateDbContext() => new(options);
        public ValueTask DisposeAsync() => connection.DisposeAsync();
        public WorkAccess Access(int person) => new(new Session(person), this);
        public NotificationService Inbox(int person, TimeProvider? clock = null, IOptions<NotificationOptions>? options = null) =>
            new(this, Access(person), clock: clock, options: options);

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection, new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connection).Options);
            await using var db = fixture.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(new Person { Id = Ana, Name = "Ana" }, new Person { Id = Bruno, Name = "Bruno" },
                new Person { Id = Clara, Name = "Clara" });
            await db.SaveChangesAsync();
            db.PersonWorkdays.AddRange(new PersonWorkday { PersonId = Ana, DayOfWeek = DayOfWeek.Monday, WorkingHours = 2 },
                new PersonWorkday { PersonId = Ana, DayOfWeek = DayOfWeek.Tuesday, WorkingHours = 2 });
            await db.SaveChangesAsync();
            return fixture;
        }
    }

    private sealed class Session(int id) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", id.ToString()),
                new Claim("auth_source", "selector")], "Cookies"))));
    }

    private sealed class BellNavigation : NavigationManager
    {
        public BellNavigation() => Initialize("https://pm.invalid/", "https://pm.invalid/initiatives");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }

    private sealed class NoticeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
