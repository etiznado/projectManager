using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public static class ProjectManagerHome
{
    internal const string InitiativeViewParameter = "view";
    internal const string InProgressView = "in-progress";

    public static string ForRole(PersonRole role) => role == PersonRole.Admin
        ? $"/initiatives?{InitiativeViewParameter}={InProgressView}"
        : "/mi-semana";
}
