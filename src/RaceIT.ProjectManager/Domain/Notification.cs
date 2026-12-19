namespace RaceIT.ProjectManager.Domain;

public enum NotificationKind
{
    AbsenceRequested, AbsenceApproved, AbsenceRejected,
    ReturnRequested, ReturnApproved, ReturnRejected,
    PersonalActivityCreated, ActivityAssigned, ActivityComment, FrontComment, LeaveCredit
}

public sealed class Notification
{
    public long Id { get; set; }
    public int RecipientId { get; init; }
    public NotificationKind Kind { get; init; }
    public long TargetId { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime? ReadAtUtc { get; set; }
    public DateTime? HiddenAtUtc { get; set; }
}
