using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record SpaceSummaryResponse(Guid Id, string Name, int SortOrder);

/// <summary>Corpo de POST /api/v1/spaces.</summary>
public sealed record CreateSpaceRequest(string? Name);

/// <summary>Corpo de PATCH /api/v1/spaces/{id}. Campo ausente não muda.</summary>
public sealed record UpdateSpaceRequest(string? Name, int? SortOrder);

// Spaces pela API (#200). Criar, editar e excluir são de Owner/Admin, como na tela.
public static class SpaceEndpoints
{
    public static RouteGroupBuilder MapSpaces(this RouteGroupBuilder api)
    {
        api.MapGet("/spaces", ListAsync)
            .WithTags("Spaces")
            .WithSummary("Lista os spaces")
            .WithDescription("Na ordem da barra lateral. Para as listas e os status de cada space, use GET /lists.");

        api.MapPost("/spaces", CreateAsync)
            .WithTags("Spaces")
            .WithSummary("Cria um space")
            .WithDescription("Só Owner/Admin: chave de leitura e escrita gerada por quem ainda é Owner ou Admin. name: até 200 caracteres. O space entra no fim da ordem.");

        api.MapPatch("/spaces/{id:guid}", UpdateAsync)
            .WithTags("Spaces")
            .WithSummary("Renomeia ou reordena um space")
            .WithDescription("Só Owner/Admin. Campo ausente não muda. sortOrder menor aparece primeiro.");

        api.MapDelete("/spaces/{id:guid}", DeleteAsync)
            .WithTags("Spaces")
            .WithSummary("Exclui um space vazio")
            .WithDescription("Só Owner/Admin, com confirm=true. Só exclui space sem tarefas ativas (409 se houver: exclua ou mova as tarefas antes). As tarefas desse space que estão na lixeira são apagadas de vez junto.");

        return api;
    }

    private static async Task<Ok<IReadOnlyList<SpaceSummaryResponse>>> ListAsync(ClaimsPrincipal user, SpaceService spaces, CancellationToken ct)
    {
        IReadOnlyList<SpaceSummaryResponse> response = (await spaces.ListAsync(user.GetWorkspaceId(), ct)).Select(ToResponse).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Created<SpaceSummaryResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateSpaceRequest body, ClaimsPrincipal user, SpaceService spaces, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await spaces.CreateAsync(user.GetWorkspaceId(), body.Name, Actor(user), ct);
        return outcome.Status == SpaceOutcomeStatus.Ok
            ? TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/spaces/{outcome.Space!.Id}", ToResponse(outcome.Space))
            : Invalid(outcome);
    }

    private static async Task<Results<Ok<SpaceSummaryResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, UpdateSpaceRequest body, ClaimsPrincipal user, SpaceService spaces, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await spaces.UpdateAsync(user.GetWorkspaceId(), id, body.Name, body.SortOrder, ct);
        return outcome.Status switch
        {
            SpaceOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Space!)),
            SpaceOutcomeStatus.NotFound => NotFound(id),
            _ => Invalid(outcome),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, SpaceService spaces, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "Para excluir, chame com confirm=true na query string (DELETE /api/v1/spaces/{id}?confirm=true).");
        }

        var outcome = await spaces.DeleteAsync(user.GetWorkspaceId(), id, Actor(user), ct);
        return outcome.Status switch
        {
            SpaceOutcomeStatus.Ok => TypedResults.NoContent(),
            SpaceOutcomeStatus.HasActiveTasks => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Space com tarefas",
                detail: $"O space ainda tem {outcome.ActiveTasks} tarefa(s) ativa(s). Exclua (DELETE /api/v1/tasks/{{idOrCode}}?confirm=true) ou mova as tarefas antes."),
            _ => NotFound(id),
        };
    }

    public static SpaceSummaryResponse ToResponse(Space s) => new(s.Id, s.Name, s.SortOrder);

    public static SpaceActor Actor(ClaimsPrincipal user) => new(user.GetKeyCreatorUserId(), user.GetKeyId());

    private static ValidationProblem Invalid(SpaceOutcome outcome) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [outcome.Error ?? "Space inválido."] });

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult NotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Space não encontrado",
        detail: $"Nenhum space {id} neste workspace. Consulte GET /api/v1/spaces.");
}
