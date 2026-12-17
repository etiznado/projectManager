namespace RaceIT.ProjectManager.Domain;

public sealed class ActivityComment
{
    public const int MaxBodyLength = 4000;

    public int Id { get; set; }
    public int ActivityId { get; set; }
    public int AuthorId { get; set; }
    public Person Author { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
    public string Body { get; set; } = "";
    public int? ReplyToId { get; init; }
    public string? MentionData { get; set; }
}

public sealed class ActivityPhoto
{
    public int Id { get; set; }
    public int ActivityId { get; set; }
    public int UploaderId { get; set; }
    public Person Uploader { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public byte[] Image { get; set; } = [];
    public byte[] Thumbnail { get; set; } = [];
}
