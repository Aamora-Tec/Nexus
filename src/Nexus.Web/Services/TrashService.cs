using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services.Webhooks;

namespace Nexus.Web.Services;

/// <summary>Quem exclui ou restaura: a pessoa na tela, ou a chave de API (ApiKeyId preenchido).</summary>
public sealed record TrashActor(string? UserId, string Name, Guid? ApiKeyId = null);

public enum TrashOutcomeStatus
{
    Ok,
    NotFound,

    // Restaurada, mas a referência externa já era de outra tarefa e foi limpa.
    OkExternalReferenceCleared,
}

public sealed record TrashOutcome(TrashOutcomeStatus Status, WorkItem? Item = null);

// Lixeira de tarefas (#198). Excluir é lógico: a tarefa ganha DeletedAtUtc e some de toda consulta
// pelo filtro global; fica restaurável até o prazo de retenção, quando o job a apaga de vez.
public class TrashService(
    IDbContextFactory<AppDbContext> dbFactory,
    AuditLogService? audit = null,
    WorkItemEventPublisher? events = null)
{
    public const int DefaultRetentionDays = 30;

    public async Task<TrashOutcome> DeleteAsync(Guid workspaceId, string idOrCode, TrashActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(idOrCode))
            .FirstOrDefaultAsync(ct);
        if (item is null)
        {
            return new TrashOutcome(TrashOutcomeStatus.NotFound);
        }

        actor = await WithNameAsync(db, actor, ct);
        item.DeletedAtUtc = DateTime.UtcNow;
        item.DeletedByUserId = actor.UserId;
        item.DeletedByName = Truncate(actor.Name);
        await db.SaveChangesAsync(ct);

        if (audit is not null)
        {
            await audit.LogAsync(actor.UserId, AuditAction.WorkItemDeleted, item.Id.ToString(), $"{item.Code} \"{item.Title}\" por {actor.Name}", ct, actor.ApiKeyId);
        }

        if (events is not null)
        {
            await events.TaskDeletedAsync(db, item.Id, new EventActor(actor.UserId, actor.Name), ct);
        }

        return new TrashOutcome(TrashOutcomeStatus.Ok, await LoadAsync(db, item.Id, ct));
    }

    public async Task<TrashOutcome> RestoreAsync(Guid workspaceId, string idOrCode, TrashActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems.IgnoreQueryFilters()
            .Where(w => w.DeletedAtUtc != null && w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(idOrCode))
            .FirstOrDefaultAsync(ct);
        if (item is null)
        {
            return new TrashOutcome(TrashOutcomeStatus.NotFound);
        }

        // Enquanto ela estava na lixeira, outra tarefa pode ter recebido a mesma referência externa
        // (o ERP reenviou). Duas ativas com a mesma referência quebrariam a deduplicação da API.
        var status = TrashOutcomeStatus.Ok;
        if (item.ExternalReference is not null && await db.WorkItems.AnyAsync(
                w => w.Id != item.Id && w.ExternalReference == item.ExternalReference && w.TaskList.Space.WorkspaceId == workspaceId, ct))
        {
            item.ExternalReference = null;
            status = TrashOutcomeStatus.OkExternalReferenceCleared;
        }

        actor = await WithNameAsync(db, actor, ct);
        item.DeletedAtUtc = null;
        item.DeletedByUserId = null;
        item.DeletedByName = null;
        item.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (audit is not null)
        {
            await audit.LogAsync(actor.UserId, AuditAction.WorkItemRestored, item.Id.ToString(), $"{item.Code} \"{item.Title}\" por {actor.Name}", ct, actor.ApiKeyId);
        }

        if (events is not null)
        {
            await events.TaskRestoredAsync(db, item.Id, new EventActor(actor.UserId, actor.Name), ct);
        }

        return new TrashOutcome(status, await LoadAsync(db, item.Id, ct));
    }

    /// <summary>As tarefas na lixeira do workspace, excluídas mais recentemente primeiro.</summary>
    public async Task<IReadOnlyList<WorkItem>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.WorkItems.IgnoreQueryFilters().AsNoTracking()
            .Where(w => w.DeletedAtUtc != null && w.TaskList.Space.WorkspaceId == workspaceId)
            .Include(w => w.Status)
            .Include(w => w.Assignee)
            .Include(w => w.TaskList)
            .OrderByDescending(w => w.DeletedAtUtc)
            .Take(500)
            .ToListAsync(ct);
    }

    /// <summary>Apaga de vez o que está na lixeira há mais de <paramref name="retentionDays"/> dias.</summary>
    /// <returns>Quantas tarefas foram apagadas.</returns>
    public async Task<int> PurgeExpiredAsync(int retentionDays, AttachmentStorageService? storage, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var expired = await db.WorkItems.IgnoreQueryFilters()
            .Where(w => w.DeletedAtUtc != null && w.DeletedAtUtc < cutoff)
            .Include(w => w.Attachments)
            .Take(1000)
            .ToListAsync(ct);
        if (expired.Count == 0)
        {
            return 0;
        }

        var ids = expired.Select(w => w.Id).ToList();

        // ParentEpicId é Restrict: as tarefas que apontam para um épico expurgado ficam sem épico.
        var children = await db.WorkItems.IgnoreQueryFilters()
            .Where(w => w.ParentEpicId != null && ids.Contains(w.ParentEpicId.Value) && !ids.Contains(w.Id))
            .ToListAsync(ct);
        foreach (var child in children)
        {
            child.ParentEpicId = null;
        }

        var files = expired.SelectMany(w => w.Attachments).Select(a => a.StoragePath).ToList();
        db.WorkItems.RemoveRange(expired);
        await db.SaveChangesAsync(ct);

        // Os arquivos saem depois do banco: se o disco falhar, sobra arquivo órfão, nunca anexo sem arquivo.
        foreach (var path in files)
        {
            storage?.Delete(path);
        }

        return expired.Count;
    }

    private static async Task<TrashActor> WithNameAsync(AppDbContext db, TrashActor actor, CancellationToken ct)
    {
        if (actor.Name.Length > 0 || actor.UserId is null)
        {
            return actor;
        }

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == actor.UserId)
            .Select(u => new { u.DisplayName, u.Email })
            .FirstOrDefaultAsync(ct);
        return actor with { Name = user is null ? "" : Api.ApiMapping.DisplayNameOf(user.DisplayName, user.Email) };
    }

    private static string Truncate(string name) =>
        name.Length <= WorkItem.MaxDeletedByNameLength ? name : name[..WorkItem.MaxDeletedByNameLength];

    private static Task<WorkItem> LoadAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.WorkItems.IgnoreQueryFilters().AsNoTracking()
            .Include(w => w.Status)
            .Include(w => w.Assignee)
            .Include(w => w.TaskList)
            .FirstAsync(w => w.Id == id, ct);
}
