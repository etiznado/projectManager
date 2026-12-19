namespace RaceIT.ProjectManager.Domain;

public sealed class OpenFrontCollaborator
{
    public int OpenFrontId { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
}

public sealed class OpenFrontComment
{
    public const int MaxBodyLength = 2000;

    public int Id { get; set; }
    public int OpenFrontId { get; set; }
    public int AuthorId { get; set; }
    public Person Author { get; set; } = null!;
    public string Body { get; set; } = "";
    public int? ReplyToId { get; init; }
    public string? MentionData { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
