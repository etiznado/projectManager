using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class AccordionSessionsTests
{
    [Theory]
    [InlineData(AccordionGroup.AdministrationInitiative, 1, true)]
    [InlineData(AccordionGroup.AdministrationInitiative, null, true)]
    [InlineData(AccordionGroup.AdministrationProject, 1, false)]
    [InlineData(AccordionGroup.AdministrationProject, null, false)]
    [InlineData(AccordionGroup.PlanInitiative, 1, false)]
    [InlineData(AccordionGroup.PlanProject, 1, false)]
    [InlineData(AccordionGroup.WeeklyPool, null, true)]
    [InlineData(AccordionGroup.WeeklyPoolProject, 1, false)]
    [InlineData(AccordionGroup.WeeklyPoolProject, null, true)]
    public void A_group_can_be_toggled_in_both_directions(AccordionGroup group, int? id, bool initial)
    {
        var preferences = new AccordionPreferences();
        Assert.Equal(initial, preferences.IsExpanded(group, id));
        preferences.Toggle(group, id);
        Assert.Equal(!initial, preferences.IsExpanded(group, id));
        preferences.SetExpanded(group, id, initial);
        Assert.Equal(initial, preferences.IsExpanded(group, id));
    }

    [Fact]
    public void Sessions_isolate_preferences_by_login_and_groups_by_view_and_id()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sessions = new AccordionSessions(cache);
        var first = sessions.For(User("first"));
        first.SetExpanded(AccordionGroup.WeeklyPoolProject, 1, true);
        first.SetExpanded(AccordionGroup.WeeklyPoolProject, null, false);

        var revisited = sessions.For(User("first"));
        Assert.True(revisited.IsExpanded(AccordionGroup.WeeklyPoolProject, 1));
        Assert.False(revisited.IsExpanded(AccordionGroup.WeeklyPoolProject, null));
        Assert.False(revisited.IsExpanded(AccordionGroup.WeeklyPoolProject, 2));
        Assert.False(revisited.IsExpanded(AccordionGroup.PlanProject, 1));

        var second = sessions.For(User("second"));
        Assert.False(second.IsExpanded(AccordionGroup.WeeklyPoolProject, 1));
        Assert.True(second.IsExpanded(AccordionGroup.WeeklyPoolProject, null));
    }

    [Fact]
    public void Forgetting_one_login_discards_its_preferences()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sessions = new AccordionSessions(cache);
        var first = User("first");
        var second = User("second");
        sessions.For(first).Toggle(AccordionGroup.WeeklyPool);
        sessions.For(second).Toggle(AccordionGroup.WeeklyPool);

        sessions.Forget(first);

        Assert.True(sessions.For(first).IsExpanded(AccordionGroup.WeeklyPool));
        Assert.False(sessions.For(second).IsExpanded(AccordionGroup.WeeklyPool));
    }

    private static ClaimsPrincipal User(string sessionId) => new(new ClaimsIdentity(
        [new Claim("PersonId", "7"), new Claim(AccordionSessions.ClaimType, sessionId)], "Cookies"));
}
