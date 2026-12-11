using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record DocSummaryResponse(Guid Id, string Title, DocPageType Type, PersonResponse? CreatedBy, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

/// <param name="Content">Texto puro, uma linha por parágrafo. Null em planilhas e arquivos importados.</param>
/// <param name="FileName">Só em arquivos importados.</param>
public sealed record DocResponse(
    Guid Id, string Title, DocPageType Type, string? Content, string? FileName, long? FileSizeBytes,
    PersonResponse? CreatedBy, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc, long Revision);

/// <summary>Corpo de POST /docs e PATCH /docs/{id}. No PATCH, campo ausente não muda; content substitui o texto inteiro.</summary>
public sealed record DocRequest(string? Title, string? Content);

// Documentos pela API (#210). Criar e editar: qualquer chave de escrita, como na tela. Excluir: a
// página de quem gerou a chave, ou qualquer uma com chave de Owner/Admin.
public static class DocEndpoints
{
    public static RouteGroupBuilder MapDocs(this RouteGroupBuilder api)
    {
        api.MapGet("/docs", ListAsync)
            .WithTags("Documentos")
            .WithSummary("Lista os documentos do workspace")
            .WithDescription("Páginas de texto, planilhas e arquivos importados, da alterada mais recentemente para a mais antiga (até 500).");

        api.MapGet("/docs/{id:guid}", GetAsync)
            .WithTags("Documentos")
            .WithSummary("Lê um documento")
            .WithDescription("content traz o texto puro, uma linha por parágrafo (só páginas de texto).");

        api.MapPost("/docs", CreateAsync)
            .WithTags("Documentos")
            .WithSummary("Cria uma página de texto")
            .WithDescription("title até 200 caracteres; content em texto puro, até 200.000 caracteres.");

        api.MapPatch("/docs/{id:guid}", UpdateAsync)
            .WithTags("Documentos")
            .WithSummary("Edita um documento")
            .WithDescription("title em qualquer página; content (só texto) substitui o texto inteiro e chega na hora para quem está com o documento aberto.");

        api.MapDelete("/docs/{id:guid}", DeleteAsync)
            .WithTags("Documentos")
            .WithSummary("Exclui um documento")
            .WithDescription("Com confirm=true. A página de quem gerou a chave, ou qualquer uma com chave de Owner/Admin. A exclusão é definitiva.");

        return api;
    }

    private static async Task<Ok<IReadOnlyList<DocSummaryResponse>>> ListAsync(ClaimsPrincipal user, DocService docs, CancellationToken ct)
    {
        IReadOnlyList<DocSummaryResponse> response = (await docs.ListAsync(user.GetWorkspaceId(), ct)).Select(ToSummary).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Ok<DocResponse>, ProblemHttpResult>> GetAsync(Guid id, ClaimsPrincipal user, DocService docs, CancellationToken ct)
    {
        var doc = await docs.GetAsync(user.GetWorkspaceId(), id, ct);
        return doc is null ? NotFound(id) : TypedResults.Ok(ToResponse(doc));
    }

    private static async Task<Results<Created<DocResponse>, ValidationProblem>> CreateAsync(
        DocRequest body, ClaimsPrincipal user, DocService docs, CancellationToken ct)
    {
        var outcome = await docs.CreateAsync(user.GetWorkspaceId(), body.Title, body.Content, user.GetKeyCreatorUserId(), ct);
        return outcome.Status == StructureOutcomeStatus.Ok
            ? TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/docs/{outcome.Value!.Id}", ToResponse(outcome.Value))
            : TypedResults.ValidationProblem(outcome.Errors!);
    }

    private static async Task<Results<Ok<DocResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, DocRequest body, ClaimsPrincipal user, DocService docs, CancellationToken ct)
    {
        var outcome = await docs.UpdateAsync(user.GetWorkspaceId(), id, body.Title, body.Content, user.GetKeyCreatorUserId(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => NotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, DocService docs, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "A exclusão do documento é definitiva. Para excluir, chame com confirm=true na query string.");
        }

        var outcome = await docs.DeleteAsync(user.GetWorkspaceId(), id, await ActorAsync(user, admin, ct), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.Forbidden => TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Documento de outra pessoa",
                detail: "A chave só exclui documentos de quem a gerou, a menos que essa pessoa seja Owner ou Admin do workspace."),
            _ => NotFound(id),
        };
    }

    public static async Task<DocActor> ActorAsync(ClaimsPrincipal user, IntegrationAdminGuard admin, CancellationToken ct) =>
        new(user.GetKeyCreatorUserId(), await admin.IsAdminKeyAsync(user, ct));

    public static DocSummaryResponse ToSummary(DocPage d) =>
        new(d.Id, d.Title, d.Type, d.CreatedByUser is null ? null : ApiMapping.ToResponse(d.CreatedByUser), d.CreatedAtUtc, d.UpdatedAtUtc);

    public static DocResponse ToResponse(DocPage d) =>
        new(d.Id, d.Title, d.Type, DocService.PlainText(d), d.FileName, d.FileSizeBytes,
            d.CreatedByUser is null ? null : ApiMapping.ToResponse(d.CreatedByUser), d.CreatedAtUtc, d.UpdatedAtUtc, d.Revision);

    private static ProblemHttpResult NotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Documento não encontrado", detail: $"Nenhum documento {id} neste workspace. Consulte GET /api/v1/docs.");
}
