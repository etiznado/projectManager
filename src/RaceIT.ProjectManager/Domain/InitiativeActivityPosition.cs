namespace RaceIT.ProjectManager.Domain;

public sealed class InitiativeActivityPosition
{
    public int PersonId { get; init; }
    public int ProjectId { get; init; }
    public int ActivityId { get; init; }
    public int Position { get; set; }
}
