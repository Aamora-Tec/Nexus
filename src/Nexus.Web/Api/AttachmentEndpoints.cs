using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record AttachmentResponse(Guid Id, Guid TaskId, string FileName, string ContentType, long SizeBytes, PersonResponse? UploadedBy, DateTime UploadedAtUtc, string ContentUrl);

// Anexos pela API (#214). Upload em multipart (campo file), com o limite de tamanho do plano.
// Excluir: quem enviou (pela chave, quem a gerou) ou Owner/Admin, como na tela.
public static class AttachmentEndpoints
{
    public static RouteGroupBuilder MapAttachments(this RouteGroupBuilder api, long largestUploadBytes)
    {
        api.MapGet("/tasks/{idOrCode}/attachments", ListAsync)
            .WithTags("Anexos")
            .WithSummary("Anexos de uma tarefa")
            .WithDescription("contentUrl baixa o arquivo com a mesma chave.");

        // O teto do corpo é o maior limite entre os planos; o limite do plano do workspace é
        // conferido depois, com mensagem própria (413).
        api.MapPost("/tasks/{idOrCode}/attachments", UploadAsync)
            .WithTags("Anexos")
            .WithSummary("Anexa um arquivo a uma tarefa")
            .WithDescription("Chave de leitura e escrita. multipart/form-data com o arquivo no campo file. Tamanho máximo conforme o plano (padrão: Pro 25 MB, Business 100 MB). Tipos: imagens, PDF, texto, CSV, Word, Excel e ZIP; o conteúdo precisa bater com o tipo.")
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(largestUploadBytes + 1024 * 1024))
            .Accepts<IFormFile>("multipart/form-data");

        api.MapGet("/attachments/{id:guid}/content", DownloadAsync)
            .WithTags("Anexos")
            .WithSummary("Baixa um anexo");

        api.MapDelete("/attachments/{id:guid}", DeleteAsync)
            .WithTags("Anexos")
            .WithSummary("Exclui um anexo")
            .WithDescription("Com confirm=true. Anexo enviado por quem gerou a chave, ou qualquer um com chave de Owner/Admin. O arquivo sai do disco.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<AttachmentResponse>>, ProblemHttpResult>> ListAsync(
        string idOrCode, ClaimsPrincipal user, AttachmentService attachments, CancellationToken ct)
    {
        var result = await attachments.ListAsync(user.GetWorkspaceId(), idOrCode, ct);
        return result is null ? TaskNotFound(idOrCode) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Created<AttachmentResponse>, ValidationProblem, ProblemHttpResult>> UploadAsync(
        string idOrCode, HttpRequest request, ClaimsPrincipal user, AttachmentService attachments, CancellationToken ct)
    {
        if (!request.HasFormContentType)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["Envie multipart/form-data com o arquivo no campo file."] });
        }

        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (file is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["Envie o arquivo no campo file."] });
        }

        await using var stream = file.OpenReadStream();
        var outcome = await attachments.UploadAsync(user.GetWorkspaceId(), idOrCode, file.FileName, file.ContentType, file.Length, stream, user.GetKeyCreatorUserId(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/attachments/{outcome.Value!.Id}/content", ToResponse(outcome.Value)),
            StructureOutcomeStatus.NotFound => TaskNotFound(idOrCode),
            StructureOutcomeStatus.TooLarge => TypedResults.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge, title: "Arquivo grande demais", detail: outcome.ErrorText),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> DownloadAsync(
        Guid id, ClaimsPrincipal user, AttachmentService attachments, CancellationToken ct)
    {
        var opened = await attachments.OpenAsync(user.GetWorkspaceId(), id, ct);
        if (opened is not { } found)
        {
            return NotFound(id);
        }

        // Sempre como download (Content-Disposition: attachment), como na tela: nada é exibido inline.
        return TypedResults.File(File.OpenRead(found.FullPath), found.Attachment.ContentType, found.Attachment.FileName);
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, AttachmentService attachments, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "O arquivo é apagado de vez. Para excluir, chame com confirm=true na query string.");
        }

        var outcome = await attachments.DeleteAsync(user.GetWorkspaceId(), id, await ActorAsync(user, admin, ct), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.Forbidden => TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Anexo de outra pessoa",
                detail: "A chave só exclui anexos enviados por quem a gerou, a menos que essa pessoa seja Owner ou Admin do workspace."),
            _ => NotFound(id),
        };
    }

    public static async Task<AttachmentActor> ActorAsync(ClaimsPrincipal user, IntegrationAdminGuard admin, CancellationToken ct) =>
        new(user.GetKeyCreatorUserId(), await admin.IsAdminKeyAsync(user, ct));

    public static AttachmentResponse ToResponse(WorkItemAttachment a) => new(
        a.Id, a.WorkItemId, a.FileName, a.ContentType, a.SizeBytes,
        a.UploadedByUser is null ? null : ApiMapping.ToResponse(a.UploadedByUser), a.UploadedAtUtc,
        $"{IntegrationApiEndpoints.RoutePrefix}/attachments/{a.Id}/content");

    public static IReadOnlyList<AttachmentResponse> ToResponse(IEnumerable<WorkItemAttachment> attachments) => attachments.Select(ToResponse).ToList();

    private static ProblemHttpResult NotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Anexo não encontrado", detail: $"Nenhum anexo {id} neste workspace.");

    private static ProblemHttpResult TaskNotFound(string idOrCode) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Tarefa não encontrada",
        detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12).");
}
