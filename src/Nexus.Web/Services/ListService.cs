using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

public enum StructureOutcomeStatus
{
    Ok,
    Invalid,
    NotFound,

    // A coluna ou a lista ainda tem tarefas ativas: mova ou exclua antes.
    HasActiveTasks,

    // Quem pediu não pode fazer isto com este registro (por exemplo, excluir página de outra pessoa).
    Forbidden,

    // O arquivo passa do limite de tamanho do plano.
    TooLarge,
}

/// <param name="Errors">Em Invalid: campo (camelCase) → mensagens.</param>
/// <param name="ActiveTasks">Em HasActiveTasks: quantas tarefas ativas impedem a ação.</param>
public sealed record StructureOutcome<T>(
    StructureOutcomeStatus Status,
    T? Value = default,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    int ActiveTasks = 0,
    int PurgedFromTrash = 0)
{
    public string ErrorText => Errors is null ? "" : string.Join(" ", Errors.SelectMany(e => e.Value));
}

/// <summary>Coluna pedida na criação de uma lista ou de uma coluna. Null = padrão.</summary>
public sealed record StatusInput(string? Name, StatusCategory? Category = null, string? Color = null, bool? IsDefault = null, int? SortOrder = null);

public sealed record TransitionInput(Guid FromStatusId, Guid ToStatusId);

// Listas, colunas de status e regras de transição (#202), para a tela, a API e o MCP. As regras
// que protegem as tarefas ficam aqui: a lista tem sempre uma coluna padrão; coluna com tarefas
// ativas não some nem muda de categoria; lista só é excluída vazia.
public partial class ListService(
    IDbContextFactory<AppDbContext> dbFactory,
    AttachmentStorageService? storage = null)
{
    public const int MaxListNameLength = 200;
    public const int MaxStatusNameLength = 100;
    public const int MaxStatusesPerList = 30;
    public const int MaxTransitionsPerList = 500;
    public const string DefaultColor = "#5B5CEB";

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    // ---- Listas ----

    /// <param name="statuses">Null ou vazio: as três colunas de sempre (A Fazer, Em Andamento, Concluído).</param>
    public async Task<StructureOutcome<TaskList>> CreateListAsync(Guid workspaceId, Guid spaceId, string? name, IReadOnlyList<StatusInput>? statuses, CancellationToken ct = default)
    {
        var errors = new Errors();
        ValidateName(errors, "name", name, MaxListNameLength, "Informe o nome da lista.");
        var columns = statuses is { Count: > 0 }
            ? statuses
            : [new StatusInput("A Fazer", StatusCategory.ToDo, IsDefault: true), new StatusInput("Em Andamento", StatusCategory.InProgress), new StatusInput("Concluído", StatusCategory.Done)];
        if (columns.Count > MaxStatusesPerList)
        {
            errors.Add("statuses", $"Uma lista pode ter até {MaxStatusesPerList} colunas.");
        }

        if (columns.Count(c => c.IsDefault == true) > 1)
        {
            errors.Add("statuses", "Só uma coluna pode ser a padrão.");
        }

        for (var i = 0; i < columns.Count; i++)
        {
            ValidateStatus(errors, $"statuses[{i}].", columns[i].Name, columns[i].Color, required: true);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Spaces.AnyAsync(s => s.Id == spaceId && s.WorkspaceId == workspaceId, ct))
        {
            errors.Add("spaceId", "Space não encontrado neste workspace.");
        }

        if (errors.Any)
        {
            return Invalid<TaskList>(errors);
        }

        var maxSortOrder = await db.TaskLists.Where(l => l.SpaceId == spaceId).MaxAsync(l => (int?)l.SortOrder, ct) ?? -1;
        var list = new TaskList { Id = Guid.NewGuid(), SpaceId = spaceId, Name = name!.Trim(), SortOrder = maxSortOrder + 1 };
        var defaultIndex = Math.Max(0, columns.ToList().FindIndex(c => c.IsDefault == true));
        for (var i = 0; i < columns.Count; i++)
        {
            list.Statuses.Add(new TaskStatusDefinition
            {
                Id = Guid.NewGuid(),
                TaskListId = list.Id,
                Name = columns[i].Name!.Trim(),
                Category = columns[i].Category ?? StatusCategory.ToDo,
                Color = columns[i].Color ?? DefaultColor,
                SortOrder = columns[i].SortOrder ?? i,
                IsDefault = i == defaultIndex,
            });
        }

        db.TaskLists.Add(list);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await LoadListAsync(db, list.Id, ct));
    }

    public async Task<StructureOutcome<TaskList>> UpdateListAsync(Guid workspaceId, Guid listId, string? name, int? sortOrder, CancellationToken ct = default)
    {
        var errors = new Errors();
        if (name is not null)
        {
            ValidateName(errors, "name", name, MaxListNameLength, "Informe o nome da lista.");
        }

        if (errors.Any)
        {
            return Invalid<TaskList>(errors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.TaskLists.FirstOrDefaultAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct);
        if (list is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        list.Name = name?.Trim() ?? list.Name;
        list.SortOrder = sortOrder ?? list.SortOrder;
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await LoadListAsync(db, list.Id, ct));
    }

    public async Task<StructureOutcome<TaskList>> DeleteListAsync(Guid workspaceId, Guid listId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.TaskLists.FirstOrDefaultAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct);
        if (list is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var active = await db.WorkItems.CountAsync(w => w.TaskListId == listId, ct);
        if (active > 0)
        {
            return new(StructureOutcomeStatus.HasActiveTasks, list, ActiveTasks: active);
        }

        // Mesmo caminho da exclusão de space: a lixeira da lista vai junto, as transições saem
        // antes (FK Restrict) e os arquivos dos anexos saem do disco depois do banco.
        var trashed = await db.WorkItems.IgnoreQueryFilters()
            .Where(w => w.TaskListId == listId)
            .Include(w => w.Attachments)
            .ToListAsync(ct);
        var files = trashed.SelectMany(w => w.Attachments).Select(a => a.StoragePath).ToList();
        db.StatusTransitions.RemoveRange(await db.StatusTransitions.Where(t => t.FromStatus.TaskListId == listId).ToListAsync(ct));
        db.WorkItems.RemoveRange(trashed);
        db.TaskLists.Remove(list);
        await db.SaveChangesAsync(ct);
        foreach (var path in files)
        {
            storage?.Delete(path);
        }

        return new(StructureOutcomeStatus.Ok, list, PurgedFromTrash: trashed.Count);
    }

    /// <summary>Quantas tarefas ativas e quantas na lixeira a lista tem, para a tela avisar antes de excluir.</summary>
    public async Task<(int Active, int Trashed)> CountTasksAsync(Guid listId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = await db.WorkItems.CountAsync(w => w.TaskListId == listId, ct);
        var trashed = await db.WorkItems.IgnoreQueryFilters().CountAsync(w => w.TaskListId == listId && w.DeletedAtUtc != null, ct);
        return (active, trashed);
    }

    // ---- Colunas de status ----

    public async Task<StructureOutcome<TaskStatusDefinition>> CreateStatusAsync(Guid workspaceId, Guid listId, StatusInput input, CancellationToken ct = default)
    {
        var errors = new Errors();
        ValidateStatus(errors, "", input.Name, input.Color, required: true);
        if (errors.Any)
        {
            return Invalid<TaskStatusDefinition>(errors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var existing = await db.TaskStatusDefinitions.Where(s => s.TaskListId == listId).ToListAsync(ct);
        if (existing.Count >= MaxStatusesPerList)
        {
            errors.Add("", $"Uma lista pode ter até {MaxStatusesPerList} colunas.");
            return Invalid<TaskStatusDefinition>(errors);
        }

        var status = new TaskStatusDefinition
        {
            Id = Guid.NewGuid(),
            TaskListId = listId,
            Name = input.Name!.Trim(),
            Category = input.Category ?? StatusCategory.ToDo,
            Color = input.Color ?? DefaultColor,
            SortOrder = input.SortOrder ?? (existing.Count == 0 ? 0 : existing.Max(s => s.SortOrder) + 1),
            IsDefault = input.IsDefault == true || existing.Count == 0,
        };
        if (status.IsDefault)
        {
            existing.ForEach(s => s.IsDefault = false);
        }

        db.TaskStatusDefinitions.Add(status);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, status);
    }

    /// <summary>Atualização parcial: null mantém. Category só muda em coluna sem tarefas ativas.</summary>
    public async Task<StructureOutcome<TaskStatusDefinition>> UpdateStatusAsync(Guid workspaceId, Guid statusId, StatusInput input, CancellationToken ct = default)
    {
        var errors = new Errors();
        ValidateStatus(errors, "", input.Name, input.Color, required: false);
        if (errors.Any)
        {
            return Invalid<TaskStatusDefinition>(errors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var status = await db.TaskStatusDefinitions.FirstOrDefaultAsync(s => s.Id == statusId && s.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (status is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (input.Category is { } category && category != status.Category)
        {
            var active = await db.WorkItems.CountAsync(w => w.StatusId == statusId, ct);
            if (active > 0)
            {
                return new(StructureOutcomeStatus.HasActiveTasks, status, ActiveTasks: active);
            }

            status.Category = category;
        }

        if (input.IsDefault == false && status.IsDefault)
        {
            errors.Add("isDefault", "A lista precisa de uma coluna padrão. Marque outra coluna como padrão em vez de desmarcar esta.");
            return Invalid<TaskStatusDefinition>(errors);
        }

        if (input.IsDefault == true && !status.IsDefault)
        {
            await foreach (var other in db.TaskStatusDefinitions.Where(s => s.TaskListId == status.TaskListId && s.IsDefault).AsAsyncEnumerable().WithCancellation(ct))
            {
                other.IsDefault = false;
            }

            status.IsDefault = true;
        }

        status.Name = input.Name?.Trim() ?? status.Name;
        status.Color = input.Color ?? status.Color;
        status.SortOrder = input.SortOrder ?? status.SortOrder;
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, status);
    }

    public async Task<StructureOutcome<TaskStatusDefinition>> DeleteStatusAsync(Guid workspaceId, Guid statusId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var status = await db.TaskStatusDefinitions.FirstOrDefaultAsync(s => s.Id == statusId && s.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (status is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var active = await db.WorkItems.CountAsync(w => w.StatusId == statusId, ct);
        if (active > 0)
        {
            return new(StructureOutcomeStatus.HasActiveTasks, status, ActiveTasks: active);
        }

        var errors = new Errors();
        if (status.IsDefault)
        {
            errors.Add("", "Esta é a coluna padrão da lista. Marque outra como padrão antes de excluí-la.");
            return Invalid<TaskStatusDefinition>(errors);
        }

        var fallback = await db.TaskStatusDefinitions.FirstOrDefaultAsync(s => s.TaskListId == status.TaskListId && s.IsDefault, ct);
        if (fallback is null)
        {
            errors.Add("", "A lista precisa de pelo menos uma coluna.");
            return Invalid<TaskStatusDefinition>(errors);
        }

        // Tarefas na lixeira ainda apontam para a coluna (FK Restrict): passam para a padrão,
        // para continuarem restauráveis.
        var trashed = await db.WorkItems.IgnoreQueryFilters().Where(w => w.StatusId == statusId).ToListAsync(ct);
        trashed.ForEach(w => w.StatusId = fallback.Id);
        db.StatusTransitions.RemoveRange(await db.StatusTransitions.Where(t => t.FromStatusId == statusId || t.ToStatusId == statusId).ToListAsync(ct));
        db.TaskStatusDefinitions.Remove(status);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, status);
    }

    // ---- Transições ----

    /// <summary>As regras da lista. Vazio: qualquer mudança de status é permitida.</summary>
    public async Task<IReadOnlyList<StatusTransition>?> ListTransitionsAsync(Guid workspaceId, Guid listId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return null;
        }

        return await db.StatusTransitions.AsNoTracking()
            .Where(t => t.FromStatus.TaskListId == listId)
            .Include(t => t.FromStatus)
            .Include(t => t.ToStatus)
            .OrderBy(t => t.FromStatus.SortOrder).ThenBy(t => t.ToStatus.SortOrder)
            .ToListAsync(ct);
    }

    /// <summary>Troca todas as regras da lista pelas informadas. Lista vazia libera qualquer mudança.</summary>
    public async Task<StructureOutcome<IReadOnlyList<StatusTransition>>> SetTransitionsAsync(Guid workspaceId, Guid listId, IReadOnlyList<TransitionInput> transitions, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var errors = new Errors();
        var statusIds = (await db.TaskStatusDefinitions.Where(s => s.TaskListId == listId).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        var pairs = transitions.Distinct().ToList();
        if (pairs.Count > MaxTransitionsPerList)
        {
            errors.Add("transitions", $"Até {MaxTransitionsPerList} regras por lista.");
        }

        for (var i = 0; i < pairs.Count; i++)
        {
            if (!statusIds.Contains(pairs[i].FromStatusId) || !statusIds.Contains(pairs[i].ToStatusId))
            {
                errors.Add($"transitions[{i}]", "Os dois status precisam ser desta lista.");
            }
            else if (pairs[i].FromStatusId == pairs[i].ToStatusId)
            {
                errors.Add($"transitions[{i}]", "Escolha dois status diferentes.");
            }
        }

        if (errors.Any)
        {
            return Invalid<IReadOnlyList<StatusTransition>>(errors);
        }

        db.StatusTransitions.RemoveRange(await db.StatusTransitions.Where(t => t.FromStatus.TaskListId == listId).ToListAsync(ct));
        db.StatusTransitions.AddRange(pairs.Select(p => new StatusTransition { Id = Guid.NewGuid(), FromStatusId = p.FromStatusId, ToStatusId = p.ToStatusId }));
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await ListTransitionsAsync(workspaceId, listId, ct));
    }

    /// <summary>Acrescenta uma regra, sem mexer nas outras (a tela de fluxo de status).</summary>
    public async Task<StructureOutcome<IReadOnlyList<StatusTransition>>> AddTransitionAsync(Guid workspaceId, Guid listId, TransitionInput transition, CancellationToken ct = default)
    {
        var current = await ListTransitionsAsync(workspaceId, listId, ct);
        if (current is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (current.Any(t => t.FromStatusId == transition.FromStatusId && t.ToStatusId == transition.ToStatusId))
        {
            var errors = new Errors();
            errors.Add("transitions", "Essa transição já existe.");
            return Invalid<IReadOnlyList<StatusTransition>>(errors);
        }

        return await SetTransitionsAsync(workspaceId, listId,
            [.. current.Select(t => new TransitionInput(t.FromStatusId, t.ToStatusId)), transition], ct);
    }

    // ---- Apoio ----

    private static void ValidateName(Errors errors, string field, string? name, int max, string emptyMessage)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            errors.Add(field, emptyMessage);
        }
        else if (trimmed.Length > max)
        {
            errors.Add(field, $"O nome pode ter no máximo {max} caracteres.");
        }
    }

    private static void ValidateStatus(Errors errors, string prefix, string? name, string? color, bool required)
    {
        if (required || name is not null)
        {
            ValidateName(errors, prefix + "name", name, MaxStatusNameLength, "Informe o nome da coluna.");
        }

        if (color is not null && !HexColor().IsMatch(color))
        {
            errors.Add(prefix + "color", "Cor em hexadecimal, como #5B5CEB.");
        }
    }

    private static StructureOutcome<T> Invalid<T>(Errors errors) => new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary());

    private static Task<TaskList> LoadListAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.TaskLists.AsNoTracking().Include(l => l.Statuses).FirstAsync(l => l.Id == id, ct);

    private sealed class Errors
    {
        private readonly Dictionary<string, List<string>> errors = [];

        public bool Any => errors.Count > 0;

        public void Add(string field, string message)
        {
            if (!errors.TryGetValue(field, out var list))
            {
                errors[field] = list = [];
            }

            list.Add(message);
        }

        public Dictionary<string, string[]> ToDictionary() => errors.ToDictionary(e => e.Key, e => e.Value.ToArray());
    }
}
