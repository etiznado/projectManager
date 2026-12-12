namespace RaceIT.ProjectManager.Domain;

public sealed class ActivityChecklist
{
    public int ActivityId { get; set; }
    public ICollection<ActivityChecklistItem> Items { get; } = new List<ActivityChecklistItem>();
}

public sealed class ActivityChecklistItem
{
    public const int MaxTextLength = 200;

    public int Id { get; set; }
    public int ActivityId { get; set; }
    public required string Text { get; set; }
    public bool IsCompleted { get; set; }
}
