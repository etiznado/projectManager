using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public static class ProjectManagerHome
{
    public static string ForRole(PersonRole role) => role == PersonRole.Admin ? "/initiatives" : "/mi-semana";
}
