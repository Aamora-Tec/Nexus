using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;
using Nexus.Web.Services.Webhooks;

namespace Nexus.Web.Api;

public sealed record CommentResponse(Guid Id, Guid TaskId, string Content, PersonResponse? Author, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

public sealed record CommentPageResponse(IReadOnlyList<CommentResponse> Items, int Page, int PageSize, int Total);

/// <summary>Corpo de POST /api/v1/tasks/{idOrCode}/comments e de PATCH /api/v1/comments/{id}.</summary>
public sealed record CommentRequest(string? Content);

// Comentários pela API (#196). O comentário sai assinado por quem gerou a chave; editar e excluir
// valem só para comentários dessa mesma conta, como numa conversa entre pessoas.
public static class CommentEndpoints
{
    public static RouteGroupBuilder MapComments(this RouteGroupBuilder api)
    {
        api.MapGet("/tasks/{idOrCode}/comments", ListAsync)
            .WithTags("Comentários")
            .WithSummary("Lista os comentários de uma tarefa")
            .WithDescription("Do mais antigo para o mais recente, paginado (pageSize até 100).");

        api.MapPost("/tasks/{idOrCode}/comments", CreateAsync)
            .WithTags("Comentários")
            .WithSummary("Comenta numa tarefa")
            .WithDescription("Exige chave de leitura e escrita. O comentário fica em nome de quem gerou a chave. content: até 4000 caracteres. Dispara comment.created.");

        api.MapPatch("/comments/{id:guid}", UpdateAsync)
            .WithTags("Comentários")
            .WithSummary("Edita um comentário")
            .WithDescription("Exige chave de leitura e escrita. Só comentários de quem gerou a chave; outro autor responde 403. Dispara comment.updated.");

        api.MapDelete("/comments/{id:guid}", DeleteAsync)
            .WithTags("Comentários")
            .WithSummary("Exclui um comentário")
            .WithDescription("Exige chave de leitura e escrita. Só comentários de quem gerou a chave; outro autor responde 403. A exclusão é definitiva. Dispara comment.deleted.");

        return api;
    }

    private static async Task<Results<Ok<CommentPageResponse>, ProblemHttpResult>> ListAsync(
        string idOrCode, int? page, int? pageSize, ClaimsPrincipal user, CommentService comments, CancellationToken ct)
    {
        var result = await comments.ListAsync(user.GetWorkspaceId(), idOrCode, page ?? 1, pageSize ?? 50, ct);
        return result is null
            ? TaskNotFound(idOrCode)
            : TypedResults.Ok(new CommentPageResponse(result.Items.Select(ToResponse).ToList(), result.Page, result.PageSize, result.Total));
    }

    private static async Task<Results<Created<CommentResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        string idOrCode, CommentRequest body, ClaimsPrincipal user, CommentService comments, CancellationToken ct)
    {
        var outcome = await comments.CreateAsync(user.GetWorkspaceId(), idOrCode, body.Content, user.GetKeyCreatorUserId(), Actor(user), ct);
        return outcome.Status switch
        {
            CommentOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/comments/{outcome.Comment!.Id}", ToResponse(outcome.Comment)),
            CommentOutcomeStatus.TaskNotFound => TaskNotFound(idOrCode),
            _ => Invalid(outcome),
        };
    }

    private static async Task<Results<Ok<CommentResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, CommentRequest body, ClaimsPrincipal user, CommentService comments, CancellationToken ct)
    {
        var outcome = await comments.UpdateAsync(user.GetWorkspaceId(), id, body.Content, user.GetKeyCreatorUserId(), Actor(user), ct);
        return outcome.Status switch
        {
            CommentOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Comment!)),
            CommentOutcomeStatus.NotFound => CommentNotFound(id),
            CommentOutcomeStatus.NotAuthor => NotAuthor(),
            _ => Invalid(outcome),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, ClaimsPrincipal user, CommentService comments, CancellationToken ct)
    {
        var outcome = await comments.DeleteAsync(user.GetWorkspaceId(), id, user.GetKeyCreatorUserId(), Actor(user), ct);
        return outcome.Status switch
        {
            CommentOutcomeStatus.Ok => TypedResults.NoContent(),
            CommentOutcomeStatus.NotAuthor => NotAuthor(),
            _ => CommentNotFound(id),
        };
    }

    public static CommentResponse ToResponse(WorkItemComment c) =>
        new(c.Id, c.WorkItemId, c.Content, c.User is null ? null : ApiMapping.ToResponse(c.User), c.CreatedAtUtc, c.UpdatedAtUtc);

    private static EventActor Actor(ClaimsPrincipal user) =>
        new(user.GetKeyCreatorUserId(), $"Integração \"{user.GetKeyName()}\"");

    private static ValidationProblem Invalid(CommentOutcome outcome) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["content"] = [outcome.Error ?? "Comentário inválido."] });

    private static ProblemHttpResult TaskNotFound(string idOrCode) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Tarefa não encontrada",
        detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12).");

    private static ProblemHttpResult CommentNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Comentário não encontrado",
        detail: $"Nenhum comentário {id} neste workspace.");

    private static ProblemHttpResult NotAuthor() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "Comentário de outra pessoa",
        detail: "A chave só edita ou exclui comentários de quem a gerou.");
}
