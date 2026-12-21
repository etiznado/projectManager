using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Api;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record PlanningItemDto(string Kind, int Id, string Name, string? Description, int? ParentId,
    DateOnly? TargetDate, decimal? CurrentEstimateHours, ActivityStatus? Status, bool IsClosed, string LastAdvance,
    long Revision, string Fingerprint, IReadOnlyList<int> PredecessorIds);
public sealed record PlanningSearchResultDto(string Kind, int Id, string Name, string Status, IReadOnlyList<PlanningPathSegmentDto> Path);
public sealed record PlanningPathSegmentDto(string Kind, int Id, string Name);
public sealed record PlanningHistoryDto(long Id, string Kind, int EntityId, string Operation, string ConnectorId,
    DateTimeOffset AtUtc, long Revision, string OldValue, string NewValue, string PlanId, string PlanApprovalReference,
    string? ApprovalId, string? ApprovalReference);

public sealed class JarvisPlanningService(IDbContextFactory<ProjectManagerDbContext> factory,
    JarvisConnectorAccess connector, Lazy<JarvisPlanningAccess> historyAccess)
{
    public async Task<IReadOnlyList<PlanningItemDto>> ListAsync(ClaimsPrincipal actor, string kind)
    {
        connector.RequireIdentity(actor);
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await ActiveAsync(db);
        var graph = await Graph.LoadAsync(db);
        var result = graph.Ids(kind).Select(id => graph.GlobalReadDto(kind, id)).ToArray();
        await tx.CommitAsync();
        return result;
    }

    public async Task<IReadOnlyList<PlanningSearchResultDto>> SearchAsync(ClaimsPrincipal actor, PlanningSearchRequest search,
        CancellationToken cancellationToken)
    {
        connector.RequireIdentity(actor);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await ActiveAsync(db, cancellationToken);

        var query = search.Q?.Trim();
        ValidateName(query);
        var terms = query!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kind = search.Kind?.Trim().ToLowerInvariant();
        if (kind is not (null or "initiative" or "project" or "activity"))
            throw new ArgumentException("Tipo inválido.");
        var initiativeName = SearchFilterName(search.Initiative);
        var projectName = SearchFilterName(search.Project);
        var initiativeId = SearchFilterId(search.InitiativeId);
        var projectId = SearchFilterId(search.ProjectId);
        bool Matches(string name, string itemKind) =>
            (kind is null || kind == itemKind) && terms.All(term => name.Contains(term, StringComparison.OrdinalIgnoreCase));

        var initiatives = await db.Initiatives.AsNoTracking()
            .Select(item => new PlanningPathSegmentDto("initiative", item.Id, item.Name))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var projects = await db.Projects.AsNoTracking()
            .Select(item => new { item.Id, item.Name, item.InitiativeId })
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var activities = await db.Activities.AsNoTracking()
            .Select(item => new { item.Id, item.Title, item.Status, item.ProjectId })
            .ToListAsync(cancellationToken);
        var closedItems = await db.JarvisPlanningStates.AsNoTracking()
            .Where(item => item.IsClosed && (item.EntityKind == "initiative" || item.EntityKind == "project"))
            .Select(item => new { item.EntityKind, item.EntityId })
            .ToListAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var closed = closedItems.Select(item => (item.EntityKind, item.EntityId)).ToHashSet();
        string ClosureStatus(PlanningPathSegmentDto segment) => closed.Contains((segment.Kind, segment.Id)) ? "Closed" : "Open";

        PlanningPathSegmentDto[] ProjectPath(int id, string name, int? initiativeId)
        {
            var project = new PlanningPathSegmentDto("project", id, name);
            return initiativeId is int parentId && initiatives.TryGetValue(parentId, out var initiative)
                ? [initiative, project]
                : [project];
        }

        var results = new List<PlanningSearchResultDto>();
        void AddResult(string status, PlanningPathSegmentDto[] path)
        {
            if (!MatchesSearchSegment(path, "initiative", initiativeName, initiativeId) ||
                !MatchesSearchSegment(path, "project", projectName, projectId))
                return;

            var item = path[^1];
            results.Add(new(item.Kind, item.Id, item.Name, status, path));
        }

        foreach (var initiative in initiatives.Values.Where(item => Matches(item.Name, "initiative")).OrderBy(item => item.Id))
        {
            AddResult(ClosureStatus(initiative), [initiative]);
        }
        foreach (var project in projects.Values.Where(item => Matches(item.Name, "project")).OrderBy(item => item.Id))
        {
            var path = ProjectPath(project.Id, project.Name, project.InitiativeId);
            AddResult(ClosureStatus(path[^1]), path);
        }
        foreach (var activity in activities.Where(item => Matches(item.Title, "activity")).OrderBy(item => item.Id))
        {
            var segment = new PlanningPathSegmentDto("activity", activity.Id, activity.Title);
            PlanningPathSegmentDto[] path = activity.ProjectId is int parentId && projects.TryGetValue(parentId, out var project)
                ? [.. ProjectPath(project.Id, project.Name, project.InitiativeId), segment]
                : [segment];
            AddResult(activity.Status.ToString(), path);
        }
        return results;
    }

    private static string? SearchFilterName(string? value)
    {
        if (value is null) return null;
        var name = value.Trim();
        ValidateName(name);
        return name;
    }

    private static int? SearchFilterId(string? value)
    {
        if (value is null) return null;
        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            return id;
        throw new ArgumentException("Identificador inválido.");
    }

    private static bool MatchesSearchSegment(PlanningPathSegmentDto[] path, string kind, string? name, int? id) =>
        name is null && id is null || path.Any(segment => segment.Kind == kind &&
            (id is null || segment.Id == id) && (name is null || string.Equals(segment.Name, name, StringComparison.OrdinalIgnoreCase)));

    public async Task<PlanningItemDto> GetAsync(ClaimsPrincipal actor, string kind, int id)
    {
        connector.RequireIdentity(actor);
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await ActiveAsync(db);
        var graph = await Graph.LoadAsync(db);
        if (!graph.Exists(kind, id)) throw new PlanningUnavailableException();
        var result = graph.GlobalReadDto(kind, id);
        await tx.CommitAsync();
        return result;
    }

    public async Task<IReadOnlyList<PlanningHistoryDto>> HistoryAsync(ClaimsPrincipal actor, string kind, int id)
    {
        connector.RequireIdentity(actor);
        var access = RequireHistoryAccess();
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await ActiveAsync(db);
        var graph = await Graph.LoadAsync(db);
        if (!graph.HistoryVisible(access, connector.PersonId, kind, id)) throw new PlanningUnavailableException();
        // History can contain former relationships. Suppress records whose snapshots mention now-inaccessible data.
        var rows = await db.JarvisPlanningChanges.AsNoTracking().Where(x => x.EntityKind == kind && x.EntityId == id && x.PersonId == connector.PersonId)
            .OrderBy(x => x.Revision).ToListAsync();
        var result = rows.Where(row => graph.SnapshotVisible(access, connector.PersonId, row.OldValue) && graph.SnapshotVisible(access, connector.PersonId, row.NewValue))
            .Select(row => new PlanningHistoryDto(row.Id, kind, id, row.Operation, row.ConnectorId, row.AtUtc,
                row.Revision, row.OldValue, row.NewValue, row.PlanId, row.PlanApprovalReference, row.ApprovalId, row.ApprovalReference)).ToArray();
        await tx.CommitAsync();
        return result;
    }

    public async Task<PlanningItemDto> CreateAsync(ClaimsPrincipal actor, string kind, PlanningCreate input)
    {
        connector.RequireIdentity(actor);
        ValidateName(input.Name);
        if (input.Description?.Length > 2000 || input.InitialEstimateHours < 0 || input.InitialEstimateHours > 99999999.99m ||
            decimal.Round(input.InitialEstimateHours, 2) != input.InitialEstimateHours) throw new ArgumentException("Entrada inválida.");
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await ActiveAsync(db);
        var graph = await Graph.LoadAsync(db);
        if (kind != "initiative") RequireParent(graph, kind, input.ParentId);
        int id;
        switch (kind)
        {
            case "initiative":
                var initiative = new Initiative { Name = input.Name.Trim(), Description = input.Description, TargetDate = input.TargetDate };
                db.Initiatives.Add(initiative);
                await db.SaveChangesAsync();
                graph.Initiatives.Add(initiative.Id, initiative);
                id = initiative.Id;
                break;
            case "project":
                var project = new Project { Name = input.Name.Trim(), Description = input.Description, InitiativeId = input.ParentId, PersonId = connector.PersonId, TargetDate = input.TargetDate };
                db.Projects.Add(project);
                await db.SaveChangesAsync();
                graph.Projects.Add(project.Id, project);
                id = project.Id;
                break;
            case "activity":
                var activity = new Activity { Title = input.Name.Trim(), Description = input.Description, ProjectId = input.ParentId, PersonId = connector.PersonId, CurrentEstimateHours = input.InitialEstimateHours };
                db.Activities.Add(activity);
                await db.SaveChangesAsync();
                graph.Activities.Add(activity.Id, activity);
                id = activity.Id;
                break;
            default: throw new ArgumentException("Tipo inválido.");
        }
        var state = new JarvisPlanningState { EntityKind = kind, EntityId = id, PersonId = connector.PersonId, Revision = 1 };
        graph.States.Add((kind, id), state);
        db.JarvisPlanningStates.Add(state);
        AddHistory(db, graph, kind, id, "created", "");
        await db.SaveChangesAsync();
        var dto = graph.GlobalReadDto(kind, id);
        await tx.CommitAsync();
        return dto;
    }

    public async Task<PlanningItemDto> MutateAsync(ClaimsPrincipal actor, string kind, int id, string operation, PlanningWrite input)
    {
        connector.RequireIdentity(actor);
        if (input.ExpectedRevision < 0 || input.ExpectedRevision == long.MaxValue || !JarvisPlanningAccess.Hash(input.ExpectedFingerprint)) throw new ArgumentException("Precondición inválida.");
        await using var db = await factory.CreateDbContextAsync();
        // Serializable protects ownership, hierarchy, sessions and the complete dependency graph until commit.
        // SQL Server may choose a deadlock victim; that request fails rather than reporting partial success.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await ActiveAsync(db);
        var graph = await Graph.LoadAsync(db);
        graph.RequireExisting(kind, id);
        var before = graph.GlobalReadDto(kind, id);
        if (before.Revision != input.ExpectedRevision || !string.Equals(before.Fingerprint, input.ExpectedFingerprint, StringComparison.OrdinalIgnoreCase)) throw new PlanningConflictException();
        var oldValue = graph.Snapshot(kind, id);
        switch (operation)
        {
            case "edit":
                ValidateName(input.Name);
                if (input.Description?.Length > 2000) throw new ArgumentException("Descripción inválida.");
                if (input.ParentSpecified) RequireParent(graph, kind, input.ParentId);
                if (kind == "initiative")
                {
                    var initiative = graph.Initiatives[id];
                    initiative.Name = input.Name!.Trim();
                    if (input.DescriptionSpecified) initiative.Description = input.Description;
                }
                else if (kind == "project")
                {
                    var project = graph.Projects[id];
                    project.Name = input.Name!.Trim();
                    if (input.DescriptionSpecified) project.Description = input.Description;
                    if (input.ParentSpecified) project.InitiativeId = input.ParentId;
                }
                else
                {
                    var activity = graph.Activities[id];
                    activity.Title = input.Name!.Trim();
                    if (input.DescriptionSpecified) activity.Description = input.Description;
                    if (input.ParentSpecified) activity.ProjectId = input.ParentId;
                }
                break;
            case "advance":
                if (string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 2000) throw new ArgumentException("Avance inválido.");
                break;
            case "status":
                if (kind != "activity" || input.Status is null || !Enum.IsDefined(input.Status.Value)) throw new ArgumentException("Estado inválido.");
                if (input.Status == ActivityStatus.Completed)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var session in graph.Records.Where(x => x.ActivityId == id && x.Kind == WorkRecordKind.Session && x.End is null))
                    {
                        if (session.Start is null || session.Start > now) throw new ArgumentException("Sesión inválida.");
                        session.End = now;
                        session.Hours = decimal.Round(PlanningRules.SessionHours(session.Start.Value, now), 2);
                    }
                }
                graph.Activities[id].Status = input.Status.Value;
                break;
            case "target-date":
                if (kind == "activity") throw new ArgumentException("Operación inválida.");
                if (kind == "initiative") graph.Initiatives[id].TargetDate = input.TargetDate;
                else graph.Projects[id].TargetDate = input.TargetDate;
                break;
            case "close":
                if (kind == "activity") throw new ArgumentException("Operación inválida.");
                break;
            case "dependencies":
                if (kind != "activity" || input.PredecessorIds is null || input.PredecessorIds.Any(x => x <= 0) || input.PredecessorIds.Count > 1000) throw new ArgumentException("Dependencias inválidas.");
                var predecessors = input.PredecessorIds.Distinct().Order().ToArray();
                if (predecessors.Contains(id)) throw new ArgumentException("Dependencia circular.");
                foreach (var predecessor in predecessors) graph.RequireExisting("activity", predecessor);
                var candidates = graph.Dependencies.Where(x => x.SuccessorId != id).Select(x => (x.PredecessorId, x.SuccessorId)).ToList();
                candidates.AddRange(predecessors.Select(p => (p, id)));
                if (PlanningRules.HasCycle(graph.Activities.Keys.ToArray(), candidates)) throw new ArgumentException("Dependencia circular.");
                if (!before.PredecessorIds.SequenceEqual(predecessors))
                {
                    var removed = graph.Dependencies.Where(x => x.SuccessorId == id && !predecessors.Contains(x.PredecessorId)).ToArray();
                    db.ActivityDependencies.RemoveRange(removed);
                    foreach (var edge in removed) graph.Dependencies.Remove(edge);
                    foreach (var predecessor in predecessors.Where(p => !graph.Dependencies.Any(x => x.PredecessorId == p && x.SuccessorId == id)))
                    {
                        var edge = new ActivityDependency { PredecessorId = predecessor, SuccessorId = id };
                        db.ActivityDependencies.Add(edge);
                        graph.Dependencies.Add(edge);
                    }
                }
                break;
            default: throw new ArgumentException("Operación inválida.");
        }
        if (!graph.States.TryGetValue((kind, id), out var state))
        {
            state = new JarvisPlanningState { EntityKind = kind, EntityId = id, PersonId = graph.EntityOwner(kind, id) ?? connector.PersonId };
            db.JarvisPlanningStates.Add(state);
            graph.States.Add((kind, id), state);
        }
        if (operation == "advance") state.LastAdvance = input.Text!;
        if (operation == "close") state.IsClosed = true;
        state.Revision = checked(state.Revision + 1);
        AddHistory(db, graph, kind, id, operation, oldValue);
        await db.SaveChangesAsync();
        var result = graph.GlobalReadDto(kind, id);
        await tx.CommitAsync();
        return result;
    }

    // All standalone routes share errors with grouped routes. Kept local to this API extension.
    public async Task<IResult> ResultAsync<T>(Func<Task<T>> action, int status = 200)
    {
        try { return Results.Json(await action(), statusCode: status); }
        catch (PlanningUnavailableException) { return Results.Json(new { error = "item_unavailable" }, statusCode: 404); }
        catch (UnauthorizedAccessException) { return Results.Json(new { error = "forbidden" }, statusCode: 403); }
        catch (PlanningConflictException) { return Results.Json(new { error = "revision_conflict" }, statusCode: 409); }
        catch (ArgumentException) { return Results.Json(new { error = "invalid_input" }, statusCode: 400); }
        catch (DbUpdateConcurrencyException) { return Results.Json(new { error = "revision_conflict" }, statusCode: 409); }
        catch (DbUpdateException) { return Results.Json(new { error = "persistence_failed" }, statusCode: 503); }
        catch (System.Data.Common.DbException) { return Results.Json(new { error = "persistence_failed" }, statusCode: 503); }
    }

    private JarvisPlanningAccess RequireHistoryAccess()
    {
        JarvisPlanningAccess access;
        try { access = historyAccess.Value; }
        catch (InvalidOperationException) { throw new UnauthorizedAccessException(); }
        if (!access.Enabled) throw new UnauthorizedAccessException();
        return access;
    }
    private async Task ActiveAsync(ProjectManagerDbContext db, CancellationToken cancellationToken = default)
    {
        if (!await db.People.AnyAsync(x => x.Id == connector.PersonId && x.IsActive, cancellationToken))
            throw new UnauthorizedAccessException();
    }
    private static void ValidateName(string? value) { if (string.IsNullOrWhiteSpace(value) || value.Length > 200) throw new ArgumentException("Nombre inválido."); }
    private static void RequireParent(Graph graph, string kind, int? parent)
    {
        if (parent is null) return;
        if (parent <= 0) throw new ArgumentException("Relación inválida.");
        graph.RequireExisting(kind == "project" ? "initiative" : "project", parent.Value);
    }
    private void AddHistory(ProjectManagerDbContext db, Graph graph, string kind, int id, string operation, string oldValue)
    {
        db.JarvisPlanningChanges.Add(new JarvisPlanningChange
        {
            EntityKind = kind, EntityId = id, PersonId = connector.PersonId, Revision = graph.States[(kind, id)].Revision,
            // Legacy columns remain intact for historical events; no plan or approval applies to a current write.
            PlanId = "", PlanApprovalReference = "", Operation = operation, ConnectorId = connector.ConnectorId,
            AtUtc = DateTimeOffset.UtcNow, OldValue = oldValue, NewValue = graph.Snapshot(kind, id)
        });
    }

    private sealed class Graph
    {
        public Dictionary<int, Initiative> Initiatives { get; private init; } = [];
        public Dictionary<int, Project> Projects { get; private init; } = [];
        public Dictionary<int, Activity> Activities { get; private init; } = [];
        public Dictionary<(string, int), JarvisPlanningState> States { get; private init; } = [];
        public List<ActivityDependency> Dependencies { get; private init; } = [];
        public List<WorkRecord> Records { get; private init; } = [];
        public static async Task<Graph> LoadAsync(ProjectManagerDbContext db) => new()
        {
            Initiatives = await db.Initiatives.ToDictionaryAsync(x => x.Id), Projects = await db.Projects.ToDictionaryAsync(x => x.Id),
            Activities = await db.Activities.ToDictionaryAsync(x => x.Id), States = (await db.JarvisPlanningStates.ToListAsync()).ToDictionary(x => (x.EntityKind, x.EntityId)),
            Dependencies = await db.ActivityDependencies.ToListAsync(), Records = await db.WorkRecords.ToListAsync()
        };
        public IEnumerable<int> Ids(string kind) => (kind switch { "initiative" => Initiatives.Keys.AsEnumerable(), "project" => Projects.Keys, "activity" => Activities.Keys, _ => [] }).Order();
        public bool Exists(string kind, int id) => kind switch
        {
            "initiative" => Initiatives.ContainsKey(id),
            "project" => Projects.ContainsKey(id),
            "activity" => Activities.ContainsKey(id),
            _ => false
        };
        public void RequireExisting(string kind, int id) { if (!Exists(kind, id)) throw new PlanningUnavailableException(); }
        public int? EntityOwner(string kind, int id) => kind switch
        {
            "initiative" => States.GetValueOrDefault((kind, id))?.PersonId,
            "project" => Projects[id].PersonId,
            "activity" => Activities[id].PersonId,
            _ => null
        };
        public bool HistoryVisible(JarvisPlanningAccess access, int owner, string kind, int id)
        {
            if (States.TryGetValue((kind, id), out var state) && state.PersonId != owner) return false;
            return kind switch
            {
                "initiative" => Initiatives.ContainsKey(id) && (access.OwnedInitiativeIds.Contains(id) || state?.CreatedInPlanId is not null && state.PersonId == owner) &&
                    Projects.Values.Where(x => x.InitiativeId == id).All(x => HistoryVisible(access, owner, "project", x.Id)),
                "project" => Projects.TryGetValue(id, out var project) && project.PersonId == owner && Activities.Values.Where(x => x.ProjectId == id).All(x => x.PersonId == owner),
                "activity" => Activities.TryGetValue(id, out var activity) && activity.PersonId == owner,
                _ => false
            };
        }
        public int? Parent(string kind, int id) => kind switch { "project" => Projects[id].InitiativeId, "activity" => Activities[id].ProjectId, _ => null };
        public IEnumerable<(string, int)> Descendants(string kind, int id)
        {
            if (kind == "initiative")
                foreach (var project in Projects.Values.Where(x => x.InitiativeId == id))
                {
                    yield return ("project", project.Id);
                    foreach (var activity in Activities.Values.Where(x => x.ProjectId == project.Id)) yield return ("activity", activity.Id);
                }
            if (kind == "project") foreach (var activity in Activities.Values.Where(x => x.ProjectId == id)) yield return ("activity", activity.Id);
        }
        private string? Description(string kind, int id) => kind switch
        {
            "initiative" => Initiatives[id].Description,
            "project" => Projects[id].Description,
            _ => Activities[id].Description
        };

        // Reads, write preconditions and write responses share the same global entity projection.
        public PlanningItemDto GlobalReadDto(string kind, int id)
        {
            var state = States.GetValueOrDefault((kind, id));
            var parent = Parent(kind, id);
            if (parent is int parentId && !Exists(kind == "activity" ? "project" : "initiative", parentId)) parent = null;
            return new(kind, id, kind switch { "initiative" => Initiatives[id].Name, "project" => Projects[id].Name, _ => Activities[id].Title },
                Description(kind, id), parent,
                kind switch { "initiative" => Initiatives[id].TargetDate, "project" => Projects[id].TargetDate, _ => null },
                kind == "activity" ? Activities[id].CurrentEstimateHours : null, kind == "activity" ? Activities[id].Status : null,
                state?.IsClosed ?? false, state?.LastAdvance ?? "", state?.Revision ?? 0, JarvisPlanningAccess.ValuesHash(SnapshotObject(kind, id)),
                kind == "activity" ? Dependencies.Where(x => x.SuccessorId == id && Exists("activity", x.PredecessorId)).Select(x => x.PredecessorId).Order().ToArray() : []);
        }
        public string Snapshot(string kind, int id) => JarvisPlanningAccess.SerializeValues(SnapshotObject(kind, id));
        private object SnapshotObject(string kind, int id)
        {
            var state = States.GetValueOrDefault((kind, id));
            return new
            {
                kind, id, owner = EntityOwner(kind, id),
                name = kind switch { "initiative" => Initiatives[id].Name, "project" => Projects[id].Name, _ => Activities[id].Title },
                description = Description(kind, id),
                parentId = Parent(kind, id),
                targetDate = kind switch { "initiative" => Initiatives[id].TargetDate, "project" => Projects[id].TargetDate, _ => null },
                estimate = kind == "activity" ? (decimal?)Activities[id].CurrentEstimateHours : null,
                status = kind == "activity" ? (ActivityStatus?)Activities[id].Status : null,
                revision = state?.Revision ?? 0, isClosed = state?.IsClosed ?? false, lastAdvance = state?.LastAdvance ?? "",
                createdInPlanId = state?.CreatedInPlanId,
                contextFingerprint = ContextFingerprint(kind, id),
                children = Descendants(kind, id).OrderBy(x => x.Item1).ThenBy(x => x.Item2).Select(x => new { kind = x.Item1, id = x.Item2 }).ToArray(),
                predecessors = kind == "activity" ? Dependencies.Where(x => x.SuccessorId == id).Select(x => x.PredecessorId).Order().ToArray() : [],
                successors = kind == "activity" ? Dependencies.Where(x => x.PredecessorId == id).Select(x => x.SuccessorId).Order().ToArray() : [],
                sessions = kind == "activity" ? Records.Where(x => x.ActivityId == id && x.Kind == WorkRecordKind.Session && x.End is null).OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.PersonId, x.Start, x.End, x.Hours }).ToArray() : []
            };
        }
        private string ContextFingerprint(string kind, int id)
        {
            var related = Descendants(kind, id).ToList();
            var parent = Parent(kind, id);
            if (parent is int parentId)
            {
                var parentKind = kind == "activity" ? "project" : "initiative";
                related.Add((parentKind, parentId));
                if (Parent(parentKind, parentId) is int initiativeId) related.Add(("initiative", initiativeId));
            }
            return JarvisPlanningAccess.ValuesHash(related.Distinct().OrderBy(x => x.Item1).ThenBy(x => x.Item2).Select(item => new
            {
                kind = item.Item1, id = item.Item2, owner = EntityOwner(item.Item1, item.Item2),
                name = item.Item1 switch { "initiative" => Initiatives[item.Item2].Name, "project" => Projects[item.Item2].Name, _ => Activities[item.Item2].Title },
                parentId = Parent(item.Item1, item.Item2),
                targetDate = item.Item1 switch { "initiative" => Initiatives[item.Item2].TargetDate, "project" => Projects[item.Item2].TargetDate, _ => null },
                status = item.Item1 == "activity" ? (ActivityStatus?)Activities[item.Item2].Status : null,
                estimate = item.Item1 == "activity" ? (decimal?)Activities[item.Item2].CurrentEstimateHours : null,
                revision = States.GetValueOrDefault(item)?.Revision ?? 0,
                predecessors = item.Item1 == "activity" ? Dependencies.Where(x => x.SuccessorId == item.Item2).Select(x => x.PredecessorId).Order().ToArray() : []
            }).ToArray());
        }
        public bool SnapshotVisible(JarvisPlanningAccess access, int owner, string json)
        {
            if (json.Length == 0) return true;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString()!;
            // New snapshots record an actual responsible person; do not reveal a foreign
            // former owner even if the entity later returns to this connector's owner.
            if (root.TryGetProperty("owner", out var snapshotOwner) && snapshotOwner.ValueKind == JsonValueKind.Number && snapshotOwner.GetInt32() != owner) return false;
            var parent = root.GetProperty("parentId");
            if (parent.ValueKind == JsonValueKind.Number && !HistoryVisible(access, owner, kind == "activity" ? "project" : "initiative", parent.GetInt32())) return false;
            foreach (var child in root.GetProperty("children").EnumerateArray()) if (!HistoryVisible(access, owner, child.GetProperty("kind").GetString()!, child.GetProperty("id").GetInt32())) return false;
            foreach (var name in new[] { "predecessors", "successors" }) foreach (var dependency in root.GetProperty(name).EnumerateArray()) if (!HistoryVisible(access, owner, "activity", dependency.GetInt32())) return false;
            foreach (var session in root.GetProperty("sessions").EnumerateArray()) if (session.GetProperty("PersonId").GetInt32() != owner) return false;
            return true;
        }
    }
}

public sealed class PlanningUnavailableException() : Exception("Elemento no disponible.");
public sealed class PlanningConflictException() : Exception("El elemento cambió. Consulta su estado vigente.");
