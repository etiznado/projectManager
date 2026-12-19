using System.ComponentModel.DataAnnotations.Schema;

namespace RaceIT.ProjectManager.Domain;

public enum AbsenceType { Sick = 1, Vacation, Compensatory, Unpaid }
public enum AbsenceStatus { Pending, Approved, Rejected, Withdrawn, Returned }

public sealed class WeekAbsence
{
    public int Id { get; set; }
    public int PersonId { get; init; }
    public Guid RequestGroupId { get; init; } = Guid.NewGuid();
    public AbsenceType Type { get; init; }
    public DateOnly Date { get; init; }
    public decimal Hours { get; init; }
    public decimal RemainingHours { get; set; }
    public int? ScheduledStartMinutes { get; set; }
    public long? DayDivisorHundredths { get; set; }
    public AbsenceStatus Status { get; set; }
    public DateTime RequestedAtUtc { get; init; }
    public DateTime? ResolvedAtUtc { get; set; }
    public int? ResolvedById { get; set; }
    public List<AbsenceReturn> Returns { get; } = [];
    [NotMapped] public AbsenceReturn? PendingReturn => Returns.SingleOrDefault(r => r.Status == AbsenceStatus.Pending);
}

public sealed class AbsenceReturn
{
    public int Id { get; set; }
    public int WeekAbsenceId { get; init; }
    public decimal Hours { get; init; }
    public AbsenceStatus Status { get; set; }
    public DateTime RequestedAtUtc { get; init; }
    public DateTime? ResolvedAtUtc { get; set; }
    public int? ResolvedById { get; set; }
}
