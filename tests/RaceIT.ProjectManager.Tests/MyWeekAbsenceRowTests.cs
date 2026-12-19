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
        var services = new ServiceCollection();
        services.AddLogging().AddMemoryCache().AddSingleton(fixture.Factory).AddSingleton<AuthenticationStateProvider, AdminSession>()
            .AddScoped<WorkAccess>().AddScoped<WeeklyPlanService>().AddScoped<UserPreferencesService>().AddScoped<ActivityService>()
            .AddScoped<TemplateService>().AddScoped<WorkRecordService>().AddScoped<AccordionSessions>()
            .AddScoped<WeeklyAbsenceService>().AddScoped<PersonalActivityService>().AddSingleton<IJSRuntime, StaticJs>();
        await using var provider = services.BuildServiceProvider();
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
        var services = new ServiceCollection();
        services.AddLogging().AddMemoryCache().AddSingleton(fixture.Factory).AddSingleton<AuthenticationStateProvider, AdminSession>()
            .AddScoped<WorkAccess>().AddScoped<WeeklyPlanService>().AddScoped<UserPreferencesService>().AddScoped<ActivityService>()
            .AddScoped<TemplateService>().AddScoped<WorkRecordService>().AddScoped<AccordionSessions>()
            .AddScoped<WeeklyAbsenceService>().AddScoped<PersonalActivityService>().AddSingleton<IJSRuntime, StaticJs>();
        await using var provider = services.BuildServiceProvider();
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

    private sealed class AdminSession : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", "1"), new Claim("auth_source", "selector")], "Synthetic"))));
    }
}
