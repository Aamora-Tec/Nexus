using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

public enum SpaceOutcomeStatus
{
    Ok,
    Invalid,
    NotFound,

    // Excluir space só vazio: as tarefas ativas precisam ir para a lixeira ou para outro space antes.
    HasActiveTasks,
}

/// <param name="ActiveTasks">Em HasActiveTasks, quantas tarefas ativas o space ainda tem.</param>
/// <param name="PurgedFromTrash">Na exclusão, quantas tarefas da lixeira foram apagadas de vez junto.</param>
public sealed record SpaceOutcome(SpaceOutcomeStatus Status, Space? Space = null, string? Error = null, int ActiveTasks = 0, int PurgedFromTrash = 0);

/// <summary>Quem age: a pessoa na tela, ou a chave de API (ApiKeyId preenchido).</summary>
public sealed record SpaceActor(string? UserId, Guid? ApiKeyId = null);

// Spaces (#200): criar, renomear, reordenar e excluir, pela tela, pela API e pelo MCP. Excluir
// só quando o space não tem tarefas ativas, para nenhuma tarefa sumir sem passar pela lixeira.
public class SpaceService(
    IDbContextFactory<AppDbContext> dbFactory,
    AuditLogService? audit = null,
    AttachmentStorageService? storage = null)
{
    public const int MaxNameLength = 200;

    public async Task<IReadOnlyList<Space>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Spaces.AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Name)
            .ToListAsync(ct);
    }

    public async Task<SpaceOutcome> CreateAsync(Guid workspaceId, string? name, SpaceActor actor, CancellationToken ct = default)
    {
        if (ValidateName(name) is { } error)
        {
            return new SpaceOutcome(SpaceOutcomeStatus.Invalid, Error: error);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var maxSortOrder = await db.Spaces.Where(s => s.WorkspaceId == workspaceId).MaxAsync(s => (int?)s.SortOrder, ct) ?? -1;
        var space = new Space
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Name = name!.Trim(),
            SortOrder = maxSortOrder + 1,
        };
        db.Spaces.Add(space);
        await db.SaveChangesAsync(ct);

        if (audit is not null)
        {
            await audit.LogAsync(actor.UserId, AuditAction.SpaceCreated, space.Id.ToString(), $"\"{space.Name}\"", ct, actor.ApiKeyId);
        }

        return new SpaceOutcome(SpaceOutcomeStatus.Ok, space);
    }

    /// <param name="name">Null mantém o nome.</param>
    /// <param name="sortOrder">Null mantém a posição; menor aparece primeiro.</param>
    public async Task<SpaceOutcome> UpdateAsync(Guid workspaceId, Guid spaceId, string? name, int? sortOrder, CancellationToken ct = default)
    {
        if (name is not null && ValidateName(name) is { } error)
        {
            return new SpaceOutcome(SpaceOutcomeStatus.Invalid, Error: error);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var space = await db.Spaces.FirstOrDefaultAsync(s => s.Id == spaceId && s.WorkspaceId == workspaceId, ct);
        if (space is null)
        {
            return new SpaceOutcome(SpaceOutcomeStatus.NotFound);
        }

        if (name is not null)
        {
            space.Name = name.Trim();
        }

        if (sortOrder is not null)
        {
            space.SortOrder = sortOrder.Value;
        }

        await db.SaveChangesAsync(ct);
        return new SpaceOutcome(SpaceOutcomeStatus.Ok, space);
    }

    public async Task<SpaceOutcome> DeleteAsync(Guid workspaceId, Guid spaceId, SpaceActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var space = await db.Spaces.FirstOrDefaultAsync(s => s.Id == spaceId && s.WorkspaceId == workspaceId, ct);
        if (space is null)
        {
            return new SpaceOutcome(SpaceOutcomeStatus.NotFound);
        }

        var activeTasks = await db.WorkItems.CountAsync(w => w.TaskList.SpaceId == spaceId, ct);
        if (activeTasks > 0)
        {
            return new SpaceOutcome(SpaceOutcomeStatus.HasActiveTasks, space, ActiveTasks: activeTasks);
        }

        // O que está na lixeira deste space vai junto (o banco apaga em cascata pela lista); os
        // arquivos dos anexos saem do disco depois do banco, como no expurgo da lixeira.
        var trashed = await db.WorkItems.IgnoreQueryFilters()
            .Where(w => w.TaskList.SpaceId == spaceId)
            .Include(w => w.Attachments)
            .ToListAsync(ct);
        var files = trashed.SelectMany(w => w.Attachments).Select(a => a.StoragePath).ToList();

        // StatusTransition aponta para os status com Restrict: sem tirar as transições antes, a
        // cascata Space -> TaskList -> TaskStatusDefinition falha.
        var transitions = await db.StatusTransitions.Where(t => t.FromStatus.TaskList.SpaceId == spaceId).ToListAsync(ct);
        db.StatusTransitions.RemoveRange(transitions);
        db.WorkItems.RemoveRange(trashed);
        db.Spaces.Remove(space);
        await db.SaveChangesAsync(ct);

        foreach (var path in files)
        {
            storage?.Delete(path);
        }

        if (audit is not null)
        {
            await audit.LogAsync(actor.UserId, AuditAction.SpaceDeleted, space.Id.ToString(),
                $"\"{space.Name}\"{(trashed.Count > 0 ? $", com {trashed.Count} tarefa(s) da lixeira" : "")}", ct, actor.ApiKeyId);
        }

        return new SpaceOutcome(SpaceOutcomeStatus.Ok, space, PurgedFromTrash: trashed.Count);
    }

    /// <summary>Quantas tarefas ativas e quantas na lixeira o space tem, para a tela avisar antes de excluir.</summary>
    public async Task<(int Active, int Trashed)> CountTasksAsync(Guid spaceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = await db.WorkItems.CountAsync(w => w.TaskList.SpaceId == spaceId, ct);
        var trashed = await db.WorkItems.IgnoreQueryFilters().CountAsync(w => w.TaskList.SpaceId == spaceId && w.DeletedAtUtc != null, ct);
        return (active, trashed);
    }

    public static string? ValidateName(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return "Informe o nome do space.";
        }

        return trimmed.Length > MaxNameLength ? $"O nome pode ter no máximo {MaxNameLength} caracteres." : null;
    }
}
