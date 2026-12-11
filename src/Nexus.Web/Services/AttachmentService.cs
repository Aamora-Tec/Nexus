using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

/// <summary>Quem envia ou exclui: a conta e se ela é Owner/Admin agora.</summary>
public sealed record AttachmentActor(string? UserId, bool IsAdmin);

// Anexos de tarefa pela API (#214). As verificações são as da tela: tipo permitido e assinatura do
// arquivo conferida contra o tipo declarado (AttachmentStorageService). O que muda é o limite de
// tamanho, que aqui vem do plano do workspace.
public class AttachmentService(
    IDbContextFactory<AppDbContext> dbFactory,
    AttachmentStorageService storage,
    WorkspacePlanService plans,
    IConfiguration configuration)
{
    public const int MaxAttachmentsPerTask = 100;

    /// <summary>Limite por plano, em bytes. Configurável por ATTACHMENT_MAX_MB_STARTER, _PRO e _BUSINESS.</summary>
    public long MaxBytesFor(WorkspacePlan plan) => MaxBytesFor(configuration, plan);

    public static long MaxBytesFor(IConfiguration configuration, WorkspacePlan plan) => plan switch
    {
        WorkspacePlan.Starter => Megabytes(configuration, "ATTACHMENT_MAX_MB_STARTER", 10),
        WorkspacePlan.Pro => Megabytes(configuration, "ATTACHMENT_MAX_MB_PRO", 25),
        _ => Megabytes(configuration, "ATTACHMENT_MAX_MB_BUSINESS", 100),
    };

    /// <summary>O maior limite entre os planos: o teto do corpo da requisição na rota de upload.</summary>
    public static long LargestLimitBytes(IConfiguration configuration) =>
        new[] { WorkspacePlan.Starter, WorkspacePlan.Pro, WorkspacePlan.Business }.Max(p => MaxBytesFor(configuration, p));

    public async Task<long> MaxBytesForWorkspaceAsync(Guid workspaceId, CancellationToken ct = default) =>
        MaxBytesFor(await plans.PlanForLimitsAsync(workspaceId, ct));

    /// <summary>Null quando a tarefa não é do workspace.</summary>
    public async Task<IReadOnlyList<WorkItemAttachment>?> ListAsync(Guid workspaceId, string taskIdOrCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskId = await FindTaskIdAsync(db, workspaceId, taskIdOrCode, ct);
        if (taskId is null)
        {
            return null;
        }

        return await db.WorkItemAttachments.AsNoTracking()
            .Where(a => a.WorkItemId == taskId)
            .Include(a => a.UploadedByUser)
            .OrderBy(a => a.UploadedAtUtc)
            .ToListAsync(ct);
    }

    public async Task<StructureOutcome<WorkItemAttachment>> UploadAsync(
        Guid workspaceId, string taskIdOrCode, string fileName, string? contentType, long length, Stream content, string? userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taskId = await FindTaskIdAsync(db, workspaceId, taskIdOrCode, ct);
        if (taskId is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        var limit = await MaxBytesForWorkspaceAsync(workspaceId, ct);
        // Só o nome, sem caminho: corta nas duas barras, porque no Linux Path.GetFileName não trata
        // a barra invertida como separador, e um cliente Windows manda "C:\pasta\arquivo.png".
        var raw = fileName ?? "";
        var name = raw[(raw.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        string? error = null;
        if (name.Length is 0 or > 255)
        {
            error = "Mande o arquivo no campo file, com nome (até 255 caracteres).";
        }
        else if (length <= 0)
        {
            error = "O arquivo está vazio.";
        }
        else if (length > limit)
        {
            return new(StructureOutcomeStatus.TooLarge, Errors: Error("file", $"O arquivo passa do limite do plano, de {limit / (1024 * 1024)} MB."));
        }
        else if (!AttachmentStorageService.IsAllowedContentType(contentType))
        {
            error = $"Tipo de arquivo não permitido. Aceitos: {string.Join(", ", AttachmentStorageService.AllowedContentTypes.Order())}.";
        }
        else if (await db.WorkItemAttachments.CountAsync(a => a.WorkItemId == taskId, ct) >= MaxAttachmentsPerTask)
        {
            error = $"A tarefa já tem {MaxAttachmentsPerTask} anexos.";
        }

        if (error is not null)
        {
            return new(StructureOutcomeStatus.Invalid, Errors: Error("file", error));
        }

        var attachmentId = Guid.NewGuid();
        string storagePath;
        try
        {
            storagePath = await storage.SaveAsync(taskId.Value, attachmentId, name, content, contentType, ct);
        }
        catch (InvalidDataException)
        {
            return new(StructureOutcomeStatus.Invalid, Errors: Error("file", $"O conteúdo não corresponde ao tipo declarado ({contentType})."));
        }

        var attachment = new WorkItemAttachment
        {
            Id = attachmentId,
            WorkItemId = taskId.Value,
            FileName = name,
            ContentType = contentType!,
            SizeBytes = length,
            StoragePath = storagePath,
            UploadedByUserId = userId,
            UploadedAtUtc = DateTime.UtcNow,
        };
        db.WorkItemAttachments.Add(attachment);
        await db.SaveChangesAsync(ct);
        return new(StructureOutcomeStatus.Ok, await db.WorkItemAttachments.AsNoTracking().Include(a => a.UploadedByUser).FirstAsync(a => a.Id == attachmentId, ct));
    }

    /// <summary>O anexo e o caminho do arquivo no disco. Null quando não é do workspace (ou o arquivo sumiu).</summary>
    public async Task<(WorkItemAttachment Attachment, string FullPath)?> OpenAsync(Guid workspaceId, Guid attachmentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var attachment = await db.WorkItemAttachments.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == attachmentId && a.WorkItem.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (attachment is null)
        {
            return null;
        }

        var path = storage.GetFullPath(attachment.StoragePath);
        return File.Exists(path) ? (attachment, path) : null;
    }

    /// <summary>Quem enviou, ou Owner/Admin, como na tela.</summary>
    public async Task<StructureOutcome<WorkItemAttachment>> DeleteAsync(Guid workspaceId, Guid attachmentId, AttachmentActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var attachment = await db.WorkItemAttachments
            .FirstOrDefaultAsync(a => a.Id == attachmentId && a.WorkItem.TaskList.Space.WorkspaceId == workspaceId, ct);
        if (attachment is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (!actor.IsAdmin && (actor.UserId is null || attachment.UploadedByUserId != actor.UserId))
        {
            return new(StructureOutcomeStatus.Forbidden, attachment, Errors: Error("", "Só quem enviou o anexo, ou um Owner/Admin, exclui."));
        }

        db.WorkItemAttachments.Remove(attachment);
        await db.SaveChangesAsync(ct);
        storage.Delete(attachment.StoragePath);
        return new(StructureOutcomeStatus.Ok, attachment);
    }

    private static long Megabytes(IConfiguration configuration, string key, int fallback) =>
        (long)Math.Max(1, configuration.GetValue(key, fallback)) * 1024 * 1024;

    private static Dictionary<string, string[]> Error(string field, string message) => new() { [field] = [message] };

    private static Task<Guid?> FindTaskIdAsync(AppDbContext db, Guid workspaceId, string idOrCode, CancellationToken ct) =>
        db.WorkItems.AsNoTracking()
            .Where(w => w.TaskList.Space.WorkspaceId == workspaceId)
            .Where(WorkItemService.Match(idOrCode))
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(ct);
}
