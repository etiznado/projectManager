namespace RaceIT.ProjectManager.Domain;

public enum LeaveDayType
{
    Sick = 1,
    Vacation = 2,
    Compensatory = 3
}

public enum LeaveDayDirection
{
    Credit = 1,
    Used = 2
}

public sealed class LeaveDayMovement
{
    public long Id { get; init; }
    public int PersonId { get; init; }
    public LeaveDayType Type { get; init; }
    public LeaveDayDirection Direction { get; init; }
    public decimal Days { get; init; }
    public DateTime RecordedAtUtc { get; init; }
    public string? RaceReference { get; init; }
    public string? RaceReferenceKey { get; init; }
    public DateOnly? RaceWorkDate { get; init; }
}
