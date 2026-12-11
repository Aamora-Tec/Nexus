using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services.Webhooks;

namespace Nexus.Web.Services;

public enum CommentOutcomeStatus
{
    Ok,
    Invalid,
    TaskNotFound,
    NotFound,

    // Só quem escreveu edita ou exclui o comentário.
    NotAuthor,
}

public sealed record CommentOutcome(CommentOutcomeStatus Status, WorkItemComment? Comment = null, string? Error = null);

public sealed record CommentPage(IReadOnlyList<WorkItemComment> Items, int Page, int PageSize, int Total);

// Comentários de tarefa (#196): o único lugar que grava comentário. Tela, API e MCP passam por
// aqui, e daqui saem os webhooks comment.created, comment.updated e comment.deleted.
public class CommentService(IDbContextFactory<AppDbContext> dbFactory, WorkItemEventPublisher? events = null)
{
    public const int MaxPageSize = 100;

    /// <summary>Do mais antigo para o mais recente. Null quando a tarefa não é do workspace.</summary>
    public async Task<CommentPage?> ListAsync(Guid workspaceId, string taskIdOrCode, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskId = await FindTaskIdAsync(db, workspaceId, taskIdOrCode, ct);
        if (taskId is null)
        {
            return null;
        }

        var query = db.WorkItemComments.AsNoTracking().Where(c => c.WorkItemId == taskId);
        var total = await query.CountAsync(ct);
        var items = await query
            .Include(c => c.User)
            .OrderBy(c => c.CreatedAtUtc).ThenBy(c => c.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);
        return new CommentPage(items, page, pageSize, total);
    }

    /// <param name="authorUserId">Conta que assina o comentário; null quando a chave não tem mais criador.</param>
    public async Task<CommentOutcome> CreateAsync(Guid workspaceId, string taskIdOrCode, string? content, string? authorUserId, EventActor? actor, CancellationToken ct = default)
    {
        if (Validate(content) is { } error)
        {
            return new CommentOutcome(CommentOutcomeStatus.Invalid, Error: error);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskId = await FindTaskIdAsync(db, workspaceId, taskIdOrCode, ct);
        if (taskId is null)
        {
            return new CommentOutcome(CommentOutcomeStatus.TaskNotFound);
        }

        var comment = new WorkItemComment
        {
            Id = Guid.NewGuid(),
            WorkItemId = taskId.Value,
            UserId = authorUserId,
            Content = content!.Trim(),
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.WorkItemComments.Add(comment);
        await db.SaveChangesAsync(ct);
        if (events is not null)
        {
            await events.CommentCreatedAsync(db, comment.Id, actor, ct);
        }

        return new CommentOutcome(CommentOutcomeStatus.Ok, await ReloadAsync(db, comment.Id, ct));
    }

    public async Task<CommentOutcome> UpdateAsync(Guid workspaceId, Guid commentId, string? content, string? editorUserId, EventActor? actor, CancellationToken ct = default)
    {
        if (Validate(content) is { } error)
        {
            return new CommentOutcome(CommentOutcomeStatus.Invalid, Error: error);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var comment = await FindAsync(db, workspaceId, commentId, ct);
        if (comment is null)
        {
            return new CommentOutcome(CommentOutcomeStatus.NotFound);
        }

        if (!IsAuthor(comment, editorUserId))
        {
            return new CommentOutcome(CommentOutcomeStatus.NotAuthor);
        }

        var previous = comment.Content;
        var trimmed = content!.Trim();
        if (trimmed != previous)
        {
            comment.Content = trimmed;
            comment.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            if (events is not null)
            {
                await events.CommentUpdatedAsync(db, comment.Id, previous, actor, ct);
            }
        }

        return new CommentOutcome(CommentOutcomeStatus.Ok, await ReloadAsync(db, comment.Id, ct));
    }

    public async Task<CommentOutcome> DeleteAsync(Guid workspaceId, Guid commentId, string? userId, EventActor? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var comment = await FindAsync(db, workspaceId, commentId, ct);
        if (comment is null)
        {
            return new CommentOutcome(CommentOutcomeStatus.NotFound);
        }

        if (!IsAuthor(comment, userId))
        {
            return new CommentOutcome(CommentOutcomeStatus.NotAuthor);
        }

        var snapshot = await ReloadAsync(db, comment.Id, ct);
        db.WorkItemComments.Remove(comment);
        await db.SaveChangesAsync(ct);
        if (events is not null)
        {
            await events.CommentDeletedAsync(db, snapshot, actor, ct);
        }

        return new CommentOutcome(CommentOutcomeStatus.Ok, snapshot);
    }

    public static string? Validate(string? content)
    {
        var trimmed = content?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return "Escreva o comentário.";
        }

        return trimmed.Length > WorkItemComment.MaxContentLength
            ? $"O comentário pode ter no máximo {WorkItemComment.MaxContentLength} caracteres."
            : null;
    }

    private static bool IsAuthor(WorkItemComment comment, string? userId) =>
        userId is not null && comment.UserId == userId;

    private static Task<Guid?> FindTaskIdAsync(AppDbContext db, Guid workspaceId, string idOrCode, CancellationToken ct) =>
        db.WorkItems.AsNoTracking()
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(idOrCode))
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(ct);

    private static Task<WorkItemComment?> FindAsync(AppDbContext db, Guid workspaceId, Guid commentId, CancellationToken ct) =>
        db.WorkItemComments
            .FirstOrDefaultAsync(c => c.Id == commentId && c.WorkItem.TaskList.Space.WorkspaceId == workspaceId, ct);

    private static Task<WorkItemComment> ReloadAsync(AppDbContext db, Guid commentId, CancellationToken ct) =>
        db.WorkItemComments.AsNoTracking().Include(c => c.User).SingleAsync(c => c.Id == commentId, ct);
}
