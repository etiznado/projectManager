namespace RaceIT.ProjectManager.Domain;

public sealed class Holiday
{
    public const int NameLimit = 120;

    public DateOnly Date { get; init; }
    public string Name { get; init; } = "";
}
