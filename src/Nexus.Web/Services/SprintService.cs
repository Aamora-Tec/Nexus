using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

/// <summary>Campos de uma sprint. Na edição, null mantém; Goal "" limpa.</summary>
public sealed record SprintInput(string? Name, string? Goal, DateOnly? StartDate, DateOnly? EndDate);

// Sprints (#208). A sprint é da lista. Iniciar e encerrar reaproveitam o WorkItemQueryService, que
// já garante uma sprint ativa por lista (índice único) e devolve ao backlog o que não terminou.
public class SprintService(IDbContextFactory<AppDbContext> dbFactory, WorkItemQueryService queries)
{
    public const int MaxNameLength = 200;
    public const int MaxGoalLength = 1000;

    /// <summary>Null quando a lista não é do workspace.</summary>
    public async Task<IReadOnlyList<Sprint>?> ListAsync(Guid workspaceId, Guid listId, bool includeCompleted, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await ListBelongsAsync(db, workspaceId, listId, ct))
        {
            return null;
        }

        return await db.Sprints.AsNoTracking()
            .Where(s => s.TaskListId == listId && (includeCompleted || s.Status != SprintStatus.Completed))
            .OrderBy(s => s.StartDateUtc).ThenBy(s => s.CreatedAtUtc)
            .ToListAsync(ct);
    }

    public async Task<StructureOutcome<Sprint>> CreateAsync(Guid workspaceId, Guid listId, SprintInput input, CancellationToken ct = default)
    {
        var errors = Validate(input, creating: true, current: null);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await ListBelongsAsync(db, workspaceId, listId, ct))
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var sprint = new Sprint
        {
            Id = Guid.NewGuid(),
            TaskListId = listId,
            Name = input.Name!.Trim(),
            Goal = string.IsNullOrWhiteSpace(input.Goal) ? null : input.Goal.Trim(),
            StartDateUtc = ToUtc(input.StartDate!.Value),
            EndDateUtc = ToUtc(input.EndDate!.Value),
            Status = SprintStatus.Planned,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.Sprints.Add(sprint);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, sprint);
    }

    public async Task<StructureOutcome<Sprint>> UpdateAsync(Guid workspaceId, Guid sprintId, SprintInput input, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sprint = await FindAsync(db, workspaceId, sprintId, ct);
        if (sprint is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var errors = Validate(input, creating: false, current: sprint);
        if (sprint.Status == SprintStatus.Completed)
        {
            Add(errors, "", "Sprint encerrada não é editada.");
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        sprint.Name = input.Name?.Trim() ?? sprint.Name;
        if (input.Goal is not null)
        {
            sprint.Goal = string.IsNullOrWhiteSpace(input.Goal) ? null : input.Goal.Trim();
        }

        sprint.StartDateUtc = input.StartDate is { } start ? ToUtc(start) : sprint.StartDateUtc;
        sprint.EndDateUtc = input.EndDate is { } end ? ToUtc(end) : sprint.EndDateUtc;
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, sprint);
    }

    public async Task<StructureOutcome<Sprint>> StartAsync(Guid workspaceId, Guid sprintId, CancellationToken ct = default)
    {
        Sprint? sprint;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            sprint = await FindAsync(db, workspaceId, sprintId, ct);
        }

        if (sprint is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var errors = new Dictionary<string, List<string>>();
        if (sprint.Status != SprintStatus.Planned)
        {
            Add(errors, "", sprint.Status == SprintStatus.Active ? "A sprint já está ativa." : "Sprint encerrada não volta a ser iniciada.");
            return Invalid(errors);
        }

        if (!await queries.StartSprintAsync(sprint.TaskListId, sprintId, ct))
        {
            Add(errors, "", "A lista já tem uma sprint ativa. Encerre a atual antes de iniciar outra.");
            return Invalid(errors);
        }

        return new(StructureOutcomeStatus.Ok, await ReloadAsync(sprintId, ct));
    }

    /// <summary>Encerra a sprint ativa; o que não terminou volta ao backlog.</summary>
    public async Task<StructureOutcome<Sprint>> CompleteAsync(Guid workspaceId, Guid sprintId, CancellationToken ct = default)
    {
        Sprint? sprint;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            sprint = await FindAsync(db, workspaceId, sprintId, ct);
        }

        if (sprint is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (sprint.Status != SprintStatus.Active)
        {
            var errors = new Dictionary<string, List<string>>();
            Add(errors, "", "Só a sprint ativa é encerrada.");
            return Invalid(errors);
        }

        await queries.CompleteSprintAsync(sprint.TaskListId, sprintId, ct);
        return new(StructureOutcomeStatus.Ok, await ReloadAsync(sprintId, ct));
    }

    /// <summary>Exclui sprint planejada ou encerrada. As tarefas dela voltam ao backlog.</summary>
    /// <returns>Em ActiveTasks, quantas tarefas voltaram ao backlog.</returns>
    public async Task<StructureOutcome<Sprint>> DeleteAsync(Guid workspaceId, Guid sprintId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sprint = await FindAsync(db, workspaceId, sprintId, ct);
        if (sprint is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (sprint.Status == SprintStatus.Active)
        {
            var errors = new Dictionary<string, List<string>>();
            Add(errors, "", "A sprint está ativa. Encerre antes de excluir.");
            return Invalid(errors);
        }

        // WorkItem.SprintId é Restrict: as tarefas (inclusive as da lixeira) saem da sprint antes.
        var tasks = await db.WorkItems.IgnoreQueryFilters().Where(w => w.SprintId == sprintId).ToListAsync(ct);
        tasks.ForEach(w => w.SprintId = null);
        db.Sprints.Remove(sprint);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, sprint, ActiveTasks: tasks.Count(w => w.DeletedAtUtc is null));
    }

    /// <summary>Põe a tarefa numa sprint da lista dela, ou no backlog (sprintId null).</summary>
    public async Task<StructureOutcome<WorkItem>> SetTaskSprintAsync(Guid workspaceId, string taskIdOrCode, Guid? sprintId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.WorkItems.AsNoTracking()
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(taskIdOrCode))
            .FirstOrDefaultAsync(ct);
        if (task is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var errors = new Dictionary<string, List<string>>();
        if (sprintId is { } id)
        {
            var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.TaskListId == task.TaskListId, ct);
            if (sprint is null)
            {
                Add(errors, "sprintId", "Use uma sprint da lista da tarefa (veja GET /api/v1/lists/{id}/sprints).");
            }
            else if (sprint.Status == SprintStatus.Completed)
            {
                Add(errors, "sprintId", "Sprint encerrada não recebe tarefas.");
            }
        }

        if (errors.Count > 0)
        {
            return new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
        }

        var lastOrder = await db.WorkItems
            .Where(w => w.TaskListId == task.TaskListId && w.SprintId == sprintId)
            .MaxAsync(w => (int?)w.SortOrder, ct) ?? -1;
        if (!await queries.UpdateWorkItemSprintAsync(task.TaskListId, task.Id, sprintId, lastOrder + 1, ct))
        {
            Add(errors, "", "A tarefa foi alterada por outra pessoa. Tente de novo.");
            return new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
        }

        return new(StructureOutcomeStatus.Ok, await db.WorkItems.AsNoTracking().FirstAsync(w => w.Id == task.Id, ct));
    }

    private static Dictionary<string, List<string>> Validate(SprintInput input, bool creating, Sprint? current)
    {
        var errors = new Dictionary<string, List<string>>();
        if (creating || input.Name is not null)
        {
            var name = input.Name?.Trim() ?? "";
            if (name.Length == 0)
            {
                Add(errors, "name", "Informe o nome da sprint.");
            }
            else if (name.Length > MaxNameLength)
            {
                Add(errors, "name", $"O nome pode ter no máximo {MaxNameLength} caracteres.");
            }
        }

        if (input.Goal?.Trim().Length > MaxGoalLength)
        {
            Add(errors, "goal", $"A meta pode ter no máximo {MaxGoalLength} caracteres.");
        }

        if (creating && input.StartDate is null)
        {
            Add(errors, "startDate", "Informe a data de início.");
        }

        if (creating && input.EndDate is null)
        {
            Add(errors, "endDate", "Informe a data de término.");
        }

        var start = input.StartDate ?? (current is null ? null : DateOnly.FromDateTime(current.StartDateUtc));
        var end = input.EndDate ?? (current is null ? null : DateOnly.FromDateTime(current.EndDateUtc));
        if (start is not null && end is not null && end <= start)
        {
            Add(errors, "endDate", "A data de término precisa ser depois da data de início.");
        }

        return errors;
    }

    private static DateTime ToUtc(DateOnly date) => DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            errors[field] = list = [];
        }

        list.Add(message);
    }

    private static StructureOutcome<Sprint> Invalid(Dictionary<string, List<string>> errors) =>
        new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));

    private static Task<bool> ListBelongsAsync(AppDbContext db, Guid workspaceId, Guid listId, CancellationToken ct) =>
        db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct);

    private static Task<Sprint?> FindAsync(AppDbContext db, Guid workspaceId, Guid sprintId, CancellationToken ct) =>
        db.Sprints.FirstOrDefaultAsync(s => s.Id == sprintId && s.TaskList.Space.WorkspaceId == workspaceId, ct);

    private async Task<Sprint> ReloadAsync(Guid sprintId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Sprints.AsNoTracking().FirstAsync(s => s.Id == sprintId, ct);
    }
}
