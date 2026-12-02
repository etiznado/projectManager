using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;

namespace RaceIT.ProjectManager.Services;

public enum AccordionGroup
{
    AdministrationInitiative,
    AdministrationProject,
    PlanInitiative,
    PlanProject,
    WeeklyPool,
    WeeklyPoolProject
}

public sealed class AccordionPreferences
{
    private readonly ConcurrentDictionary<(AccordionGroup Group, int? Id), byte> overrides = new();

    public bool IsExpanded(AccordionGroup group, int? id = null) =>
        IsInitiallyExpanded(group, id) != overrides.ContainsKey((group, id));

    public void SetExpanded(AccordionGroup group, int? id, bool expanded)
    {
        if (expanded == IsInitiallyExpanded(group, id)) overrides.TryRemove((group, id), out _);
        else overrides.TryAdd((group, id), 0);
    }

    public void Toggle(AccordionGroup group, int? id = null) =>
        SetExpanded(group, id, !IsExpanded(group, id));

    private static bool IsInitiallyExpanded(AccordionGroup group, int? id) =>
        group is AccordionGroup.AdministrationInitiative or AccordionGroup.WeeklyPool ||
        group == AccordionGroup.WeeklyPoolProject && id is null;
}

public sealed class AccordionSessions(IMemoryCache cache)
{
    public const string ClaimType = "accordion_session";
    private readonly object gate = new();

    public AccordionPreferences For(ClaimsPrincipal user)
    {
        if (SessionKey(user) is not { } key) return new();

        lock (gate)
            return cache.GetOrCreate(key, entry =>
            {
                entry.SetSlidingExpiration(TimeSpan.FromHours(8));
                return new AccordionPreferences();
            })!;
    }

    public void Forget(ClaimsPrincipal user)
    {
        if (SessionKey(user) is not { } key) return;

        lock (gate) cache.Remove(key);
    }

    private static string? SessionKey(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && user.FindFirst(ClaimType) is { Value: var session }
            ? $"{ClaimType}:{session}"
            : null;
}
