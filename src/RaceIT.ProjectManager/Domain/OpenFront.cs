namespace RaceIT.ProjectManager.Domain;

public enum RaceControlIssuePhase { Ready = 0, InProgress = 1, Closed = 2 }

public enum OpenFrontStatus { InProgress = 0, NeedsDecision = 1, Waiting = 2, Archived = 3 }

public sealed class OpenFront
{
    public int Id { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public string Title { get; set; } = "";
    public string? Context { get; set; }
    public OpenFrontStatus Status { get; set; }
    public string LastAdvance { get; set; } = "";
    public string NextStep { get; set; } = "";
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastMonitorReviewAtUtc { get; set; }
    public long Revision { get; set; }
    public string? GitHubRepository { get; set; }
    public int? GitHubIssueNumber { get; set; }
    public RaceControlIssuePhase? RaceControlPhase { get; set; }
}
