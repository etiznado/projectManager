using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Data;

public sealed class ProjectManagerDbContext(DbContextOptions<ProjectManagerDbContext> options)
    : DbContext(options)
{
    internal const string LeaveDayRaceIndexName = "IX_LeaveDayMovements_PersonId_RaceReferenceKey";

    public DbSet<Person> People => Set<Person>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<LeaveDayMovement> LeaveDayMovements => Set<LeaveDayMovement>();
    public DbSet<WeekAbsence> WeekAbsences => Set<WeekAbsence>();
    public DbSet<Holiday> Holidays => Set<Holiday>();
    public DbSet<PersonalActivity> PersonalActivities => Set<PersonalActivity>();
    public DbSet<AbsenceReturn> AbsenceReturns => Set<AbsenceReturn>();
    public DbSet<PersonWorkday> PersonWorkdays => Set<PersonWorkday>();
    public DbSet<Initiative> Initiatives => Set<Initiative>();
    public DbSet<InitiativeExpansion> InitiativeExpansions => Set<InitiativeExpansion>();
    public DbSet<InitiativeActivityPosition> InitiativeActivityPositions => Set<InitiativeActivityPosition>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Activity> Activities => Set<Activity>();
    public DbSet<ActivityComment> ActivityComments => Set<ActivityComment>();
    public DbSet<ActivityPhoto> ActivityPhotos => Set<ActivityPhoto>();
    public DbSet<ActivityChecklist> ActivityChecklists => Set<ActivityChecklist>();
    public DbSet<ActivityChecklistItem> ActivityChecklistItems => Set<ActivityChecklistItem>();
    public DbSet<ActivityDependency> ActivityDependencies => Set<ActivityDependency>();
    public DbSet<WeeklyPlan> WeeklyPlans => Set<WeeklyPlan>();
    public DbSet<PlanBlock> PlanBlocks => Set<PlanBlock>();
    public DbSet<WeeklyDistributionDraft> WeeklyDistributionDrafts => Set<WeeklyDistributionDraft>();
    public DbSet<WorkRecord> WorkRecords => Set<WorkRecord>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TemplateItem> TemplateItems => Set<TemplateItem>();
    public DbSet<Continuation> Continuations => Set<Continuation>();
    public DbSet<GoogleIdentityLink> GoogleIdentityLinks => Set<GoogleIdentityLink>();
    public DbSet<GoogleInvitation> GoogleInvitations => Set<GoogleInvitation>();
    public DbSet<AuthenticationAuditEvent> AuthenticationAuditEvents => Set<AuthenticationAuditEvent>();
    public DbSet<OpenFront> OpenFronts => Set<OpenFront>();
    public DbSet<OpenFrontCollaborator> OpenFrontCollaborators => Set<OpenFrontCollaborator>();
    public DbSet<OpenFrontComment> OpenFrontComments => Set<OpenFrontComment>();
    public DbSet<OpenFrontChange> OpenFrontChanges => Set<OpenFrontChange>();
    public DbSet<JarvisPlanningState> JarvisPlanningStates => Set<JarvisPlanningState>();
    public DbSet<JarvisPlanningChange> JarvisPlanningChanges => Set<JarvisPlanningChange>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Notification>(notification =>
        {
            notification.HasOne<Person>().WithMany().HasForeignKey(x => x.RecipientId);
            notification.HasIndex(x => new { x.RecipientId, x.Id });
            notification.HasIndex(x => new { x.RecipientId, x.ReadAtUtc });
        });
        model.Entity<PersonWorkday>().HasKey(x => new { x.PersonId, x.DayOfWeek });
        model.Entity<InitiativeExpansion>(expansion =>
        {
            expansion.HasKey(x => new { x.PersonId, x.Kind, x.GroupId });
            expansion.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId);
        });
        model.Entity<InitiativeActivityPosition>(position =>
        {
            position.HasKey(x => new { x.PersonId, x.ProjectId, x.ActivityId });
            position.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.NoAction);
            position.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.NoAction);
            position.HasOne<Activity>().WithMany().HasForeignKey(x => x.ActivityId);
        });
        model.Entity<LeaveDayMovement>(movement =>
        {
            movement.HasOne<WeekAbsence>().WithMany().HasForeignKey(x => x.WeekAbsenceId).OnDelete(DeleteBehavior.NoAction);
            movement.HasOne<AbsenceReturn>().WithMany().HasForeignKey(x => x.AbsenceReturnId).OnDelete(DeleteBehavior.NoAction);
            movement.HasIndex(x => x.WeekAbsenceId).IsUnique().HasFilter("[WeekAbsenceId] IS NOT NULL");
            movement.HasIndex(x => x.AbsenceReturnId).IsUnique().HasFilter("[AbsenceReturnId] IS NOT NULL");
            movement.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId);
            movement.HasIndex(x => new { x.PersonId, x.RecordedAtUtc, x.Id }).IsDescending(false, true, true);
            movement.HasIndex(x => new { x.PersonId, x.RaceReferenceKey })
                .HasDatabaseName(LeaveDayRaceIndexName)
                .IsUnique().HasFilter("[RaceReferenceKey] IS NOT NULL");
            if (Database.IsSqlServer())
                movement.Property(x => x.RaceReferenceKey).UseCollation("Latin1_General_100_BIN2");
            movement.ToTable(table =>
            {
                table.HasCheckConstraint("CK_LeaveDayMovement_Type", "[Type] IN (1, 2, 3)");
                table.HasCheckConstraint("CK_LeaveDayMovement_Direction", "[Direction] IN (1, 2)");
                var days = Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite" ? "CAST([Days] AS NUMERIC)" : "[Days]";
                table.HasCheckConstraint("CK_LeaveDayMovement_Days",
                    $"({days} > 0 AND [FractionNumerator] IS NULL AND [FractionDenominator] IS NULL) OR " +
                    $"({days} = 0 AND [FractionNumerator] IS NOT NULL AND [FractionNumerator] > 0 AND " +
                    "[FractionDenominator] IS NOT NULL AND [FractionDenominator] > 0)");
                table.HasCheckConstraint("CK_LeaveDayMovement_Race",
                    "([RaceReference] IS NULL AND [RaceReferenceKey] IS NULL AND [RaceWorkDate] IS NULL) OR " +
                    "([RaceReference] IS NOT NULL AND [RaceReference] <> '' AND [RaceReferenceKey] IS NOT NULL AND " +
                    "[RaceReferenceKey] <> '' AND [RaceWorkDate] IS NOT NULL AND [Type] = 3 AND [Direction] = 1 AND " +
                    "CAST([Days] AS decimal(10,2)) = 1.50)");
                if (Database.IsSqlServer())
                    table.HasCheckConstraint("CK_LeaveDayMovement_RaceWeekend",
                        "[RaceWorkDate] IS NULL OR DATEDIFF(day, CONVERT(date, '00010101', 112), [RaceWorkDate]) % 7 IN (5, 6)");
            });
        });
        model.Entity<JarvisPlanningState>().HasKey(x => new { x.EntityKind, x.EntityId });
        model.Entity<Holiday>(holiday =>
        {
            holiday.HasKey(x => x.Date);
            holiday.Property(x => x.Date).ValueGeneratedNever();
            holiday.Property(x => x.Name).IsRequired();
        });

        model.Entity<WeekAbsence>(absence =>
        {
            absence.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId);
            absence.HasMany(x => x.Returns).WithOne().HasForeignKey(x => x.WeekAbsenceId);
            absence.Property(x => x.RequestGroupId).HasDefaultValueSql("NEWID()");
            absence.HasIndex(x => new { x.RequestGroupId, x.Date }).IsUnique();
            absence.HasIndex(x => new { x.PersonId, x.Date }).HasFilter("[Status] IN (0, 1)");
            absence.Property(x => x.Status).IsConcurrencyToken();
            absence.Property(x => x.RemainingHours).IsConcurrencyToken();
            absence.ToTable(table => table.HasCheckConstraint("CK_WeekAbsence_ScheduledStartMinutes",
                "[ScheduledStartMinutes] IS NULL OR ([ScheduledStartMinutes] >= 0 AND [ScheduledStartMinutes] % 15 = 0)"));
        });
        model.Entity<PersonalActivity>(activity =>
        {
            activity.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId);
            activity.HasIndex(x => new { x.PersonId, x.Start });
            activity.Property(x => x.Start).HasPrecision(0);
            activity.Property(x => x.End).HasPrecision(0);
            activity.ToTable(t => t.HasCheckConstraint("CK_PersonalActivity_Period", "[End] > [Start]"));
        });
        model.Entity<AbsenceReturn>(request =>
        {
            request.HasIndex(x => x.WeekAbsenceId).IsUnique().HasFilter("[Status] = 0");
            request.Property(x => x.Status).IsConcurrencyToken();
        });
        model.Entity<JarvisPlanningState>().Property(x => x.Revision).IsConcurrencyToken();
        model.Entity<JarvisPlanningChange>().HasIndex(x => new { x.EntityKind, x.EntityId, x.Revision }).IsUnique();
        model.Entity<JarvisPlanningChange>().HasIndex(x => x.ApprovalId).IsUnique().HasFilter("[ApprovalId] IS NOT NULL");
        model.Entity<ActivityComment>(entity =>
        {
            entity.HasIndex(x => new { x.ActivityId, x.Id });
            entity.HasOne<Activity>().WithMany().HasForeignKey(x => x.ActivityId);
            entity.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<ActivityPhoto>(entity =>
        {
            entity.HasIndex(x => new { x.ActivityId, x.Id });
            entity.HasOne<Activity>().WithMany().HasForeignKey(x => x.ActivityId);
            entity.HasOne(x => x.Uploader).WithMany().HasForeignKey(x => x.UploaderId).OnDelete(DeleteBehavior.NoAction);
            entity.ToTable(t => t.HasCheckConstraint("CK_ActivityPhotos_Dimensions",
                "[Width] BETWEEN 1 AND 1200 AND [Height] BETWEEN 1 AND 1200"));
        });
        model.Entity<ActivityChecklist>(entity =>
        {
            entity.HasKey(x => x.ActivityId);
            entity.Property(x => x.ActivityId).ValueGeneratedNever();
            entity.HasOne<Activity>().WithOne().HasForeignKey<ActivityChecklist>(x => x.ActivityId)
                .OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<ActivityChecklistItem>(entity =>
        {
            entity.Property(x => x.Text).HasMaxLength(ActivityChecklistItem.MaxTextLength);
            entity.HasIndex(x => new { x.ActivityId, x.Id });
            entity.HasOne<ActivityChecklist>().WithMany(x => x.Items).HasForeignKey(x => x.ActivityId)
                .OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<ActivityDependency>().HasKey(x => new { x.PredecessorId, x.SuccessorId });
        model.Entity<ActivityDependency>()
            .HasOne(x => x.Predecessor).WithMany(a => a.Outgoing).HasForeignKey(x => x.PredecessorId);
        model.Entity<ActivityDependency>()
            .HasOne(x => x.Successor).WithMany(a => a.Incoming).HasForeignKey(x => x.SuccessorId);

        model.Entity<Continuation>()
            .HasOne(x => x.FromActivity).WithMany(a => a.ContinuationsFrom).HasForeignKey(x => x.FromActivityId);
        model.Entity<Continuation>()
            .HasOne(x => x.ToActivity).WithMany(a => a.ContinuationsTo).HasForeignKey(x => x.ToActivityId);

        model.Entity<WeeklyPlan>().HasIndex(x => new { x.PersonId, x.WeekStart }).IsUnique();
        model.Entity<TemplateItem>().Property(x => x.DistributionHoursPerDay).HasPrecision(10, 2);
        model.Entity<TemplateItem>().ToTable(t => t.HasCheckConstraint("CK_TemplateItem_Distribution",
            "([DistributionDaysMask] IS NULL AND [DistributionHoursPerDay] IS NULL) OR ([DistributionDaysMask] IS NOT NULL AND [DistributionHoursPerDay] IS NOT NULL AND [DistributionDaysMask] >= 1 AND [DistributionDaysMask] <= 127 AND [DistributionHoursPerDay] > 0)"));
        model.Entity<WeeklyDistributionDraft>().HasKey(x => new { x.PersonId, x.ActivityId, x.WeekStart });
        model.Entity<WeeklyDistributionDraft>().Property(x => x.HoursPerDay).HasPrecision(10, 2);
        model.Entity<WeeklyDistributionDraft>().Property(x => x.DailyHoursJson).HasMaxLength(160);
        model.Entity<WeeklyDistributionDraft>().Property(x => x.Revision).IsConcurrencyToken();
        model.Entity<WeeklyDistributionDraft>().HasOne(x => x.Person).WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.NoAction);
        model.Entity<WeeklyDistributionDraft>().HasOne(x => x.Activity).WithMany().HasForeignKey(x => x.ActivityId).OnDelete(DeleteBehavior.NoAction);
        model.Entity<WeeklyDistributionDraft>().Property(draft => draft.State).HasDefaultValue(WeeklyDistributionDraftState.Available);
        model.Entity<WeeklyDistributionDraft>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_WeeklyDistributionDraft_Days", "[DaysMask] >= 1 AND [DaysMask] <= 127");
            t.HasCheckConstraint("CK_WeeklyDistributionDraft_Hours", "[HoursPerDay] > 0");
            t.HasCheckConstraint("CK_WeeklyDistributionDraft_Revision", "[Revision] > 0");
            t.HasCheckConstraint("CK_WeeklyDistributionDraft_State", "[State] IN (0, 1, 2)");
        });
        model.Entity<PlanBlock>().HasIndex(x => x.WeeklyPlanId);
        model.Entity<PlanBlock>().HasIndex(x => new { x.WeeklyPlanId, x.ActivityId, x.ScheduledDate })
            .HasFilter("[ScheduledDate] IS NOT NULL");
        model.Entity<GoogleIdentityLink>().HasIndex(x => new { x.Issuer, x.Subject }).IsUnique();
        model.Entity<GoogleIdentityLink>().HasIndex(x => x.PersonId).IsUnique();
        model.Entity<GoogleInvitation>().HasIndex(x => x.TokenHash).IsUnique();
        model.Entity<OpenFront>().HasIndex(x => x.PersonId);
        model.Entity<OpenFront>().Property(x => x.Revision).IsConcurrencyToken();
        model.Entity<OpenFront>().HasIndex(x => new { x.PersonId, x.GitHubRepository, x.GitHubIssueNumber })
            .IsUnique().HasFilter("[GitHubRepository] IS NOT NULL AND [GitHubIssueNumber] IS NOT NULL");
        model.Entity<OpenFrontChange>().HasIndex(x => new { x.OpenFrontId, x.Revision }).IsUnique();
        model.Entity<OpenFrontChange>().HasOne(x => x.OpenFront).WithMany().HasForeignKey(x => x.OpenFrontId);
        model.Entity<OpenFrontCollaborator>(entity =>
        {
            entity.HasKey(x => new { x.OpenFrontId, x.PersonId });
            entity.HasIndex(x => new { x.PersonId, x.OpenFrontId });
            entity.HasOne<OpenFront>().WithMany().HasForeignKey(x => x.OpenFrontId);
            entity.HasOne(x => x.Person).WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<OpenFrontComment>(entity =>
        {
            entity.HasIndex(x => new { x.OpenFrontId, x.Id });
            entity.HasOne<OpenFront>().WithMany().HasForeignKey(x => x.OpenFrontId);
            entity.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.NoAction);
        });
        model.Entity<OpenFront>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_OpenFront_Status", "[Status] >= 0 AND [Status] <= 3");
            t.HasCheckConstraint("CK_OpenFront_Revision", "[Revision] >= 0");
            t.HasCheckConstraint("CK_OpenFront_RaceControlIssue",
                "([GitHubRepository] IS NULL AND [GitHubIssueNumber] IS NULL AND [RaceControlPhase] IS NULL) OR " +
                "([GitHubRepository] IS NOT NULL AND [GitHubIssueNumber] IS NOT NULL AND [GitHubIssueNumber] > 0 AND " +
                "[RaceControlPhase] IS NOT NULL AND [RaceControlPhase] BETWEEN 0 AND 2)");
        });

        model.Entity<PersonWorkday>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_PersonWorkday_Hours", "[WorkingHours] >= 0 AND [WorkingHours] <= 24");
            t.HasCheckConstraint("CK_PersonWorkday_Day", "[DayOfWeek] >= 0 AND [DayOfWeek] <= 6");
        });
        model.Entity<Person>().HasOne<Person>().WithMany().HasForeignKey(p => p.DefaultWeekPersonId)
            .OnDelete(DeleteBehavior.NoAction);
        model.Entity<Person>().ToTable(t => t.HasCheckConstraint("CK_Person_Capacity", "[WeeklyCapacityHours] >= 0"));
        model.Entity<Activity>().ToTable(t => t.HasCheckConstraint("CK_Activity_Estimate", "[CurrentEstimateHours] >= 0"));
        model.Entity<ActivityDependency>().ToTable(t => t.HasCheckConstraint("CK_Dependency_NotSelf", "[PredecessorId] <> [SuccessorId]"));
        model.Entity<PlanBlock>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_PlanBlock_Hours", "[PlannedHours] > 0");
            t.HasCheckConstraint("CK_PlanBlock_ScheduledStart",
                "[ScheduledStartMinutes] IS NULL OR ([ScheduledDate] IS NOT NULL AND [ScheduledStartMinutes] >= 0)");
        });
        model.Entity<WorkRecord>().ToTable(t => t.HasCheckConstraint("CK_WorkRecord_Hours", "[Hours] >= 0"));
        // SQLite lacks instant comparisons for DateTimeOffset. Store these instants as UTC ticks there.
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var instant = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
                value => value.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
            model.Entity<WorkRecord>().Property(record => record.Start).HasConversion(instant);
            model.Entity<WorkRecord>().Property(record => record.End).HasConversion(instant);
            model.Entity<OpenFront>().Property(front => front.LastMonitorReviewAtUtc).HasConversion(instant);
        }

        // Cuenta administradora inicial; jornada por defecto repartida de lunes a sábado.
        model.Entity<Person>().HasData(new Person
        {
            Id = 1,
            Name = "Administrador",
            Role = PersonRole.Admin,
            PlanningMode = PlanningMode.ByDeliverables,
            WeeklyCapacityHours = 45,
            IsActive = true
        });
        var workdays = new List<PersonWorkday>();
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            workdays.Add(new PersonWorkday
            {
                PersonId = 1,
                DayOfWeek = day,
                WorkingHours = day == DayOfWeek.Sunday ? 0 : day == DayOfWeek.Saturday ? 5m : 8m
            });
        }
        model.Entity<PersonWorkday>().HasData(workdays);

        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                if (property.ClrType == typeof(string))
                    property.SetMaxLength(property.Name is "Description" or "Note" ? 2000 : 200);
                if (property.ClrType == typeof(decimal))
                {
                    property.SetPrecision(10);
                    property.SetScale(2);
                }
            }
            foreach (var foreignKey in entity.GetForeignKeys())
                foreignKey.DeleteBehavior = DeleteBehavior.NoAction;
        }
        model.Entity<GoogleIdentityLink>().Property(x => x.Subject).HasMaxLength(255);
        model.Entity<Holiday>().Property(x => x.Name).HasMaxLength(Holiday.NameLimit);
        model.Entity<GoogleInvitation>().Property(x => x.ExpectedEmail).HasMaxLength(320);
        model.Entity<GoogleInvitation>().Property(x => x.ExpectedSubject).HasMaxLength(255);
        model.Entity<ActivityComment>().Property(x => x.Body).HasMaxLength(ActivityComment.MaxBodyLength);
        model.Entity<OpenFrontComment>().Property(x => x.Body).HasMaxLength(OpenFrontComment.MaxBodyLength);
        model.Entity<ActivityComment>().Property(x => x.MentionData).HasMaxLength(8000);
        model.Entity<OpenFrontComment>().Property(x => x.MentionData).HasMaxLength(8000);
        model.Entity<OpenFront>().Property(x => x.LastAdvance).HasMaxLength(2000);
        model.Entity<OpenFront>().Property(x => x.NextStep).HasMaxLength(2000);
        model.Entity<OpenFrontChange>().Property(x => x.OldValue).HasMaxLength(2000);
        model.Entity<OpenFrontChange>().Property(x => x.NewValue).HasMaxLength(2000);
        model.Entity<JarvisPlanningState>().Property(x => x.LastAdvance).HasMaxLength(2000);
        model.Entity<JarvisPlanningChange>().Property(x => x.PlanApprovalReference).HasMaxLength(2000);
        model.Entity<JarvisPlanningChange>().Property(x => x.ApprovalReference).HasMaxLength(2000);
        model.Entity<JarvisPlanningChange>().Property(x => x.OldValue).Metadata.SetMaxLength(null);
        model.Entity<JarvisPlanningChange>().Property(x => x.NewValue).Metadata.SetMaxLength(null);
    }
}
