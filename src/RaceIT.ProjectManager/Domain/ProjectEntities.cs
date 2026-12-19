namespace RaceIT.ProjectManager.Domain;

public enum PersonRole { User, Admin }
public enum PlanningMode { Weekly, ByDeliverables }
public enum ActivityStatus { Pending, InProgress, Completed }
public enum WorkRecordKind { Session, Manual }
public enum TemplateCategory { Before, During, After }

public sealed class Person
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public PersonRole Role { get; set; }
    public int? DefaultWeekPersonId { get; set; }
    public PlanningMode PlanningMode { get; set; }
    public decimal WeeklyCapacityHours { get; set; } = 45;
    public bool IsActive { get; set; } = true;
    public ICollection<PersonWorkday> Workdays { get; set; } = new List<PersonWorkday>();
}

public sealed class GoogleIdentityLink
{
    public int Id { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public string Issuer { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class GoogleInvitation
{
    public int Id { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public string ExpectedEmail { get; set; } = "";
    public string? ExpectedIssuer { get; set; }
    public string? ExpectedSubject { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? ConsumedAtUtc { get; set; }
    public bool IsBootstrap { get; set; }
    public int? IssuedByPersonId { get; set; }
    public DateTimeOffset IssuedAtUtc { get; set; }
}

public sealed class AuthenticationAuditEvent
{
    public long Id { get; set; }
    public string Action { get; set; } = "";
    public int? PersonId { get; set; }
    public DateTimeOffset AtUtc { get; set; }
}

public sealed class PersonWorkday
{
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public DayOfWeek DayOfWeek { get; set; }
    public decimal WorkingHours { get; set; }
}

public sealed class Initiative
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public DateOnly? TargetDate { get; set; }
    public ICollection<Project> Projects { get; set; } = new List<Project>();
}

public sealed class Project
{
    public int Id { get; set; }
    public int? InitiativeId { get; set; }
    public Initiative? Initiative { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public DateOnly? TargetDate { get; set; }
    public DateOnly? EstimatedDate { get; set; }
    public int? PersonId { get; set; }
    public Person? Person { get; set; }
    public ICollection<Activity> Activities { get; set; } = new List<Activity>();
}

public sealed class Activity
{
    public int Id { get; set; }
    public int? ProjectId { get; set; }
    public Project? Project { get; set; }
    public int? PersonId { get; set; }
    public Person? Person { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public decimal CurrentEstimateHours { get; set; }
    public ActivityStatus Status { get; set; } = ActivityStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public ICollection<ActivityDependency> Incoming { get; set; } = new List<ActivityDependency>();
    public ICollection<ActivityDependency> Outgoing { get; set; } = new List<ActivityDependency>();
    public ICollection<Continuation> ContinuationsFrom { get; set; } = new List<Continuation>();
    public ICollection<Continuation> ContinuationsTo { get; set; } = new List<Continuation>();
}

// Finish-to-start dependency; a predecessor may belong to another project.
public sealed class ActivityDependency
{
    public int PredecessorId { get; set; }
    public Activity Predecessor { get; set; } = null!;
    public int SuccessorId { get; set; }
    public Activity Successor { get; set; } = null!;
}

public sealed class WeeklyPlan
{
    public int Id { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public DateOnly WeekStart { get; set; }
    public ICollection<PlanBlock> Blocks { get; set; } = new List<PlanBlock>();
}

public sealed class PlanBlock
{
    public int Id { get; set; }
    public int WeeklyPlanId { get; set; }
    public WeeklyPlan WeeklyPlan { get; set; } = null!;
    public int ActivityId { get; set; }
    public Activity Activity { get; set; } = null!;
    public int Position { get; set; }
    public decimal PlannedHours { get; set; }
    public DateOnly? ScheduledDate { get; set; }
    public int? ScheduledStartMinutes { get; set; }
    public bool KeepsAutomaticSlot { get; set; }
}

public enum WeeklyDistributionDraftState { Available = 0, Retained = 1, DotDerived = 2 }

public sealed class WeeklyDistributionDraft
{
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public int ActivityId { get; set; }
    public Activity Activity { get; set; } = null!;
    public DateOnly WeekStart { get; set; }
    public int DaysMask { get; set; }
    public decimal HoursPerDay { get; set; }
    public string? DailyHoursJson { get; set; }
    public long Revision { get; set; }
    public WeeklyDistributionDraftState State { get; set; }
}

public sealed class WorkRecord
{
    public DateOnly? ManualWorkDate { get; init; }
    public int Id { get; set; }
    public int PersonId { get; set; }
    public Person Person { get; set; } = null!;
    public int ActivityId { get; set; }
    public Activity Activity { get; set; } = null!;
    public WorkRecordKind Kind { get; set; }
    public DateTimeOffset? Start { get; set; }
    public DateTimeOffset? End { get; set; }
    public decimal Hours { get; set; }
    public string? Note { get; set; }
}

public sealed class Template
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public TemplateCategory Category { get; set; }
    public ICollection<TemplateItem> Items { get; set; } = new List<TemplateItem>();
}

public sealed class TemplateItem
{
    public int Id { get; set; }
    public int TemplateId { get; set; }
    public Template Template { get; set; } = null!;
    public string Title { get; set; } = "";
    public decimal EstimatedHours { get; set; }
    public int? DistributionDaysMask { get; set; }
    public decimal? DistributionHoursPerDay { get; set; }
    public int Order { get; set; }
}

// Vínculo de continuación manual entre una actividad anterior y su continuación.
public sealed class Continuation
{
    public int Id { get; set; }
    public int FromActivityId { get; set; }
    public Activity FromActivity { get; set; } = null!;
    public int ToActivityId { get; set; }
    public Activity ToActivity { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
