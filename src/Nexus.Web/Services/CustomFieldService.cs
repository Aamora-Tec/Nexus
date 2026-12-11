using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

/// <summary>Opção de um campo Select. Com Id: a opção existente (mantida ou renomeada). Sem Id: opção nova.</summary>
public sealed record CustomFieldOptionInput(Guid? Id, string? Label);

/// <summary>Valor de um campo numa tarefa, já com o rótulo da opção quando o campo é Select.</summary>
public sealed record TaskCustomFieldValue(CustomFieldDefinition Field, string? Value, string? OptionLabel);

// Campos personalizados (#206). O campo pertence à lista; o valor fica numa linha por (tarefa,
// campo), sempre como texto: número em formato invariante, data yyyy-MM-dd, Select com o id da
// opção. Tela, API e MCP gravam por aqui, com a mesma validação.
public class CustomFieldService(IDbContextFactory<AppDbContext> dbFactory)
{
    public const int MaxNameLength = 200;
    public const int MaxOptionLength = 200;
    public const int MaxValueLength = 2000;
    public const int MaxFieldsPerList = 50;
    public const int MaxOptionsPerField = 100;

    /// <summary>Null quando a lista não é do workspace.</summary>
    public async Task<IReadOnlyList<CustomFieldDefinition>?> ListAsync(Guid workspaceId, Guid listId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return null;
        }

        return await Fields(db).Where(f => f.TaskListId == listId).ToListAsync(ct);
    }

    public async Task<StructureOutcome<CustomFieldDefinition>> CreateAsync(
        Guid workspaceId, Guid listId, string? name, CustomFieldType type, bool required, IReadOnlyList<string>? options, CancellationToken ct = default)
    {
        var errors = new Errors();
        ValidateName(errors, name);
        var labels = (options ?? []).Select(o => o?.Trim() ?? "").Where(o => o.Length > 0).Distinct().ToList();
        if (type == CustomFieldType.Select)
        {
            ValidateOptions(errors, labels);
        }
        else if (labels.Count > 0)
        {
            errors.Add("options", "Só campos Select têm opções.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TaskLists.AnyAsync(l => l.Id == listId && l.Space.WorkspaceId == workspaceId, ct))
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var existing = await db.CustomFieldDefinitions.Where(f => f.TaskListId == listId).Select(f => f.SortOrder).ToListAsync(ct);
        if (existing.Count >= MaxFieldsPerList)
        {
            errors.Add("", $"Uma lista pode ter até {MaxFieldsPerList} campos.");
        }

        if (errors.Any)
        {
            return errors.Invalid<CustomFieldDefinition>();
        }

        var field = new CustomFieldDefinition
        {
            Id = Guid.NewGuid(),
            TaskListId = listId,
            Name = name!.Trim(),
            Type = type,
            Required = required,
            SortOrder = existing.Count == 0 ? 0 : existing.Max() + 1,
        };
        for (var i = 0; i < labels.Count; i++)
        {
            field.Options.Add(new CustomFieldOption { Id = Guid.NewGuid(), Label = labels[i], SortOrder = i });
        }

        db.CustomFieldDefinitions.Add(field);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await Fields(db).FirstAsync(f => f.Id == field.Id, ct));
    }

    /// <param name="options">Null mantém as opções. Informado (só Select): a lista completa, na ordem.</param>
    public async Task<StructureOutcome<CustomFieldDefinition>> UpdateAsync(
        Guid workspaceId, Guid fieldId, string? name, bool? required, int? sortOrder, IReadOnlyList<CustomFieldOptionInput>? options, CancellationToken ct = default)
    {
        var errors = new Errors();
        if (name is not null)
        {
            ValidateName(errors, name);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var field = await db.CustomFieldDefinitions.Include(f => f.Options)
            .FirstOrDefaultAsync(f => f.Id == fieldId && f.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (field is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (options is not null)
        {
            if (field.Type != CustomFieldType.Select)
            {
                errors.Add("options", "Só campos Select têm opções.");
            }
            else
            {
                ValidateOptions(errors, options.Select(o => o.Label?.Trim() ?? "").ToList());
                if (options.Any(o => o.Id is { } id && field.Options.All(x => x.Id != id)))
                {
                    errors.Add("options", "Opção com id que não é deste campo. Para criar uma opção, mande sem id.");
                }
            }
        }

        if (errors.Any)
        {
            return errors.Invalid<CustomFieldDefinition>();
        }

        field.Name = name?.Trim() ?? field.Name;
        field.Required = required ?? field.Required;
        field.SortOrder = sortOrder ?? field.SortOrder;
        if (options is not null)
        {
            var keep = options.Where(o => o.Id is not null).Select(o => o.Id!.Value).ToHashSet();
            var removed = field.Options.Where(o => !keep.Contains(o.Id)).ToList();

            // O valor de um Select guarda o id da opção como texto: opção que sai deixa o campo
            // vazio nas tarefas que a usavam, em vez de um id órfão.
            var removedIds = removed.Select(o => o.Id.ToString()).ToList();
            db.CustomFieldValues.RemoveRange(await db.CustomFieldValues.IgnoreQueryFilters()
                .Where(v => v.CustomFieldDefinitionId == field.Id && removedIds.Contains(v.Value)).ToListAsync(ct));
            db.CustomFieldOptions.RemoveRange(removed);
            for (var i = 0; i < options.Count; i++)
            {
                var label = options[i].Label!.Trim();
                if (options[i].Id is { } id)
                {
                    var option = field.Options.First(o => o.Id == id);
                    option.Label = label;
                    option.SortOrder = i;
                }
                else
                {
                    db.CustomFieldOptions.Add(new CustomFieldOption { Id = Guid.NewGuid(), CustomFieldDefinitionId = field.Id, Label = label, SortOrder = i });
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await Fields(db).FirstAsync(f => f.Id == field.Id, ct));
    }

    /// <summary>Exclui o campo e os valores dele em todas as tarefas.</summary>
    /// <returns>Em ActiveTasks, quantos valores foram apagados.</returns>
    public async Task<StructureOutcome<CustomFieldDefinition>> DeleteAsync(Guid workspaceId, Guid fieldId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var field = await db.CustomFieldDefinitions.FirstOrDefaultAsync(f => f.Id == fieldId && f.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (field is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        // CustomFieldValue -> definição é Restrict: os valores saem antes.
        var values = await db.CustomFieldValues.IgnoreQueryFilters().Where(v => v.CustomFieldDefinitionId == fieldId).ToListAsync(ct);
        db.CustomFieldValues.RemoveRange(values);
        db.CustomFieldDefinitions.Remove(field);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, field, ActiveTasks: values.Count);
    }

    /// <summary>Todos os campos da lista da tarefa, com o valor (ou null). Null quando a tarefa não é do workspace.</summary>
    public async Task<IReadOnlyList<TaskCustomFieldValue>?> GetTaskValuesAsync(Guid workspaceId, string taskIdOrCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await FindTaskAsync(db, workspaceId, taskIdOrCode, tracked: false, ct);
        return task is null ? null : await TaskValuesAsync(db, task, ct);
    }

    /// <summary>
    /// Grava valores na tarefa. Só os campos informados mudam; null ou "" limpa. Select aceita o id
    /// ou o rótulo da opção.
    /// </summary>
    public async Task<StructureOutcome<IReadOnlyList<TaskCustomFieldValue>>> SetTaskValuesAsync(
        Guid workspaceId, string taskIdOrCode, IReadOnlyDictionary<Guid, string?> values, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await FindTaskAsync(db, workspaceId, taskIdOrCode, tracked: true, ct);
        if (task is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var fields = await Fields(db).Where(f => f.TaskListId == task.TaskListId).ToListAsync(ct);
        var errors = new Errors();
        var normalized = new Dictionary<Guid, string?>();
        foreach (var (fieldId, raw) in values)
        {
            var field = fields.FirstOrDefault(f => f.Id == fieldId);
            if (field is null)
            {
                errors.Add(fieldId.ToString(), "Campo que não é da lista da tarefa (veja GET /api/v1/lists/{id}/custom-fields).");
                continue;
            }

            if (Normalize(field, raw, out var value) is { } error)
            {
                errors.Add(fieldId.ToString(), error);
                continue;
            }

            if (value is null && field.Required)
            {
                errors.Add(fieldId.ToString(), $"O campo \"{field.Name}\" é obrigatório.");
                continue;
            }

            normalized[fieldId] = value;
        }

        if (errors.Any)
        {
            return errors.Invalid<IReadOnlyList<TaskCustomFieldValue>>();
        }

        var existing = await db.CustomFieldValues.Where(v => v.WorkItemId == task.Id).ToListAsync(ct);
        var changed = false;
        foreach (var (fieldId, value) in normalized)
        {
            var row = existing.FirstOrDefault(v => v.CustomFieldDefinitionId == fieldId);
            if (value is null)
            {
                if (row is not null)
                {
                    db.CustomFieldValues.Remove(row);
                    changed = true;
                }
            }
            else if (row is null)
            {
                db.CustomFieldValues.Add(new CustomFieldValue { Id = Guid.NewGuid(), WorkItemId = task.Id, CustomFieldDefinitionId = fieldId, Value = value });
                changed = true;
            }
            else if (row.Value != value)
            {
                row.Value = value;
                changed = true;
            }
        }

        if (changed)
        {
            task.UpdatedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await TaskValuesAsync(db, task, ct));
    }

    /// <summary>Converte o texto recebido no formato guardado. Devolve a mensagem de erro, ou null.</summary>
    public static string? Normalize(CustomFieldDefinition field, string? raw, out string? value)
    {
        value = null;
        var text = raw?.Trim() ?? "";
        if (text.Length == 0)
        {
            return null;
        }

        if (text.Length > MaxValueLength)
        {
            return $"Até {MaxValueLength} caracteres.";
        }

        switch (field.Type)
        {
            case CustomFieldType.Number:
                if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                {
                    return "Número com ponto decimal, como 12.5.";
                }

                value = number.ToString(CultureInfo.InvariantCulture);
                return null;
            case CustomFieldType.Date:
                if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    return "Data no formato yyyy-MM-dd.";
                }

                value = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return null;
            case CustomFieldType.Select:
                var option = field.Options.FirstOrDefault(o => o.Id.ToString().Equals(text, StringComparison.OrdinalIgnoreCase))
                             ?? field.Options.FirstOrDefault(o => o.Label.Equals(text, StringComparison.OrdinalIgnoreCase));
                if (option is null)
                {
                    return $"Opção inexistente. Use uma de: {string.Join(", ", field.Options.Select(o => o.Label))}.";
                }

                value = option.Id.ToString();
                return null;
            default:
                value = text;
                return null;
        }
    }

    private static async Task<IReadOnlyList<TaskCustomFieldValue>> TaskValuesAsync(AppDbContext db, WorkItem task, CancellationToken ct)
    {
        var fields = await Fields(db).Where(f => f.TaskListId == task.TaskListId).ToListAsync(ct);
        var values = await db.CustomFieldValues.AsNoTracking().Where(v => v.WorkItemId == task.Id).ToDictionaryAsync(v => v.CustomFieldDefinitionId, v => v.Value, ct);
        return fields.Select(f =>
        {
            var value = values.GetValueOrDefault(f.Id);
            var label = f.Type == CustomFieldType.Select && value is not null
                ? f.Options.FirstOrDefault(o => o.Id.ToString() == value)?.Label
                : null;
            return new TaskCustomFieldValue(f, value, label);
        }).ToList();
    }

    private static IQueryable<CustomFieldDefinition> Fields(AppDbContext db) =>
        db.CustomFieldDefinitions.AsNoTracking()
            .Include(f => f.Options.OrderBy(o => o.SortOrder))
            .OrderBy(f => f.SortOrder).ThenBy(f => f.Name);

    private static Task<WorkItem?> FindTaskAsync(AppDbContext db, Guid workspaceId, string idOrCode, bool tracked, CancellationToken ct)
    {
        var query = db.WorkItems.Where(w => w.TaskList.Space.WorkspaceId == workspaceId).Where(WorkItemService.Match(idOrCode));
        return (tracked ? query : query.AsNoTracking()).FirstOrDefaultAsync(ct);
    }

    private static void ValidateName(Errors errors, string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            errors.Add("name", "Informe o nome do campo.");
        }
        else if (trimmed.Length > MaxNameLength)
        {
            errors.Add("name", $"O nome pode ter no máximo {MaxNameLength} caracteres.");
        }
    }

    private static void ValidateOptions(Errors errors, IReadOnlyList<string> labels)
    {
        if (labels.Count == 0)
        {
            errors.Add("options", "Um campo Select precisa de pelo menos uma opção.");
        }
        else if (labels.Count > MaxOptionsPerField)
        {
            errors.Add("options", $"Até {MaxOptionsPerField} opções por campo.");
        }

        if (labels.Any(l => l.Length == 0))
        {
            errors.Add("options", "Toda opção precisa de rótulo.");
        }

        if (labels.Any(l => l.Length > MaxOptionLength))
        {
            errors.Add("options", $"Rótulo de opção com até {MaxOptionLength} caracteres.");
        }

        if (labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Count)
        {
            errors.Add("options", "Rótulos de opção repetidos.");
        }
    }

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

        public StructureOutcome<T> Invalid<T>() =>
            new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }
}
