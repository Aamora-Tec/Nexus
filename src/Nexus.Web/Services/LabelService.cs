using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

/// <summary>Campos de uma etiqueta. Na edição, null mantém o valor; Description "" limpa.</summary>
public sealed record LabelInput(string? Name, string? Color, string? Description = null, int? SortOrder = null);

// Etiquetas (#204). No Nexus a etiqueta pertence à lista: só vale para as tarefas dela. Tela, API
// e MCP criam, editam, excluem e aplicam por aqui.
public partial class LabelService(IDbContextFactory<AppDbContext> dbFactory)
{
    public const int MaxNameLength = 50;
    public const int MaxDescriptionLength = 200;
    public const int MaxLabelsPerList = 100;
    public const int MaxLabelsPerTask = 20;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    /// <summary>Null quando a lista não é do workspace.</summary>
    public async Task<IReadOnlyList<Label>?> ListAsync(Guid workspaceId, Guid listId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return null;
        }

        return await db.Labels.AsNoTracking()
            .Where(l => l.TaskListId == listId)
            .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
            .ToListAsync(ct);
    }

    public async Task<StructureOutcome<Label>> CreateAsync(Guid workspaceId, Guid listId, LabelInput input, CancellationToken ct = default)
    {
        var errors = Validate(input, creating: true);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var existing = await db.Labels.Where(l => l.TaskListId == listId).Select(l => l.SortOrder).ToListAsync(ct);
        if (existing.Count >= MaxLabelsPerList)
        {
            Add(errors, "", $"Uma lista pode ter até {MaxLabelsPerList} etiquetas.");
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var label = new Label
        {
            Id = Guid.NewGuid(),
            TaskListId = listId,
            Name = input.Name!.Trim(),
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
            Color = input.Color!,
            SortOrder = input.SortOrder ?? (existing.Count == 0 ? 0 : existing.Max() + 1),
        };
        db.Labels.Add(label);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, label);
    }

    public async Task<StructureOutcome<Label>> UpdateAsync(Guid workspaceId, Guid labelId, LabelInput input, CancellationToken ct = default)
    {
        var errors = Validate(input, creating: false);
        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var label = await db.Labels.FirstOrDefaultAsync(l => l.Id == labelId && l.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (label is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        label.Name = input.Name?.Trim() ?? label.Name;
        label.Color = input.Color ?? label.Color;
        label.SortOrder = input.SortOrder ?? label.SortOrder;
        if (input.Description is not null)
        {
            label.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        }

        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, label);
    }

    /// <summary>Exclui a etiqueta e a tira de todas as tarefas (inclusive as da lixeira).</summary>
    /// <returns>Em ActiveTasks, de quantas tarefas ela saiu.</returns>
    public async Task<StructureOutcome<Label>> DeleteAsync(Guid workspaceId, Guid labelId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var label = await db.Labels.FirstOrDefaultAsync(l => l.Id == labelId && l.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (label is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var links = await db.WorkItemLabels.IgnoreQueryFilters().Where(l => l.LabelId == labelId).ToListAsync(ct);
        db.WorkItemLabels.RemoveRange(links);
        db.Labels.Remove(label);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, label, ActiveTasks: links.Count);
    }

    /// <summary>As etiquetas de uma tarefa. Null quando a tarefa não é do workspace.</summary>
    public async Task<IReadOnlyList<Label>?> GetTaskLabelsAsync(Guid workspaceId, string taskIdOrCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskId = await FindTaskIdAsync(db, workspaceId, taskIdOrCode, ct);
        if (taskId is null)
        {
            return null;
        }

        return await db.WorkItemLabels.AsNoTracking()
            .Where(l => l.WorkItemId == taskId)
            .Select(l => l.Label)
            .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
            .ToListAsync(ct);
    }

    /// <summary>Troca as etiquetas da tarefa pelas informadas (todas da lista da tarefa). Vazio tira todas.</summary>
    public async Task<StructureOutcome<IReadOnlyList<Label>>> SetTaskLabelsAsync(Guid workspaceId, string taskIdOrCode, IReadOnlyList<Guid> labelIds, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.WorkItems
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(taskIdOrCode))
            .FirstOrDefaultAsync(ct);
        if (task is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var wanted = labelIds.Distinct().ToList();
        var errors = new Dictionary<string, List<string>>();
        if (wanted.Count > MaxLabelsPerTask)
        {
            Add(errors, "labelIds", $"Até {MaxLabelsPerTask} etiquetas por tarefa.");
        }

        var valid = (await db.Labels.Where(l => l.TaskListId == task.TaskListId && wanted.Contains(l.Id)).Select(l => l.Id).ToListAsync(ct)).ToHashSet();
        if (wanted.Any(id => !valid.Contains(id)))
        {
            Add(errors, "labelIds", "Use etiquetas da lista da tarefa (veja GET /api/v1/lists/{id}/labels).");
        }

        if (errors.Count > 0)
        {
            return new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
        }

        var current = await db.WorkItemLabels.Where(l => l.WorkItemId == task.Id).ToListAsync(ct);
        var changed = false;
        foreach (var link in current.Where(l => !valid.Contains(l.LabelId)))
        {
            db.WorkItemLabels.Remove(link);
            changed = true;
        }

        foreach (var id in valid.Except(current.Select(l => l.LabelId)))
        {
            db.WorkItemLabels.Add(new WorkItemLabel { Id = Guid.NewGuid(), WorkItemId = task.Id, LabelId = id });
            changed = true;
        }

        // Quem sincroniza por updatedSince precisa ver a tarefa de novo.
        if (changed)
        {
            task.UpdatedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await GetTaskLabelsAsync(workspaceId, task.Id.ToString(), ct));
    }

    private static Dictionary<string, List<string>> Validate(LabelInput input, bool creating)
    {
        var errors = new Dictionary<string, List<string>>();
        if (creating || input.Name is not null)
        {
            var name = input.Name?.Trim() ?? "";
            if (name.Length == 0)
            {
                Add(errors, "name", "Informe o nome da etiqueta.");
            }
            else if (name.Length > MaxNameLength)
            {
                Add(errors, "name", $"O nome pode ter no máximo {MaxNameLength} caracteres.");
            }
        }

        if ((creating || input.Color is not null) && (input.Color is null || !HexColor().IsMatch(input.Color)))
        {
            Add(errors, "color", "Cor em hexadecimal, como #61BD4F.");
        }

        if (input.Description?.Trim().Length > MaxDescriptionLength)
        {
            Add(errors, "description", $"A descrição pode ter no máximo {MaxDescriptionLength} caracteres.");
        }

        return errors;
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            errors[field] = list = [];
        }

        list.Add(message);
    }

    private static StructureOutcome<Label> Invalid(Dictionary<string, List<string>> errors) =>
        new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));

    private static Task<Guid?> FindTaskIdAsync(AppDbContext db, Guid workspaceId, string idOrCode, CancellationToken ct) =>
        db.WorkItems.AsNoTracking()
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(idOrCode))
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(ct);
}
