namespace RaceIT.ProjectManager.Domain;

public enum InitiativeExpansionKind { Initiative, Project }

public readonly record struct InitiativeExpansionGroup(InitiativeExpansionKind Kind, int GroupId);

public sealed class InitiativeExpansion
{
    public int PersonId { get; init; }
    public InitiativeExpansionKind Kind { get; init; }
    public int GroupId { get; init; }
}
