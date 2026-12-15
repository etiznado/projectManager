namespace RaceIT.ProjectManager.Domain;

public sealed class PersonalActivity
{
    public const string DefaultTitle = "Actividad personal";
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 2000;

    public int Id { get; set; }
    public int PersonId { get; init; }
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public string Title { get; init; } = DefaultTitle;
    public string? Description { get; init; }
}
