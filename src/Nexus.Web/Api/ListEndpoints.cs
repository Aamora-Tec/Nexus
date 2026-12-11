using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record StatusDetailResponse(Guid Id, string Name, StatusCategory Category, bool IsDefault, string? Color, int SortOrder);

public sealed record ListDetailResponse(Guid Id, Guid SpaceId, string Name, int SortOrder, IReadOnlyList<StatusDetailResponse> Statuses);

public sealed record TransitionResponse(Guid Id, Guid FromStatusId, string FromStatusName, Guid ToStatusId, string ToStatusName);

/// <summary>Coluna no corpo de POST /lists e POST /lists/{id}/statuses, e de PATCH /statuses/{id}.</summary>
public sealed record StatusRequest(string? Name, StatusCategory? Category, string? Color, bool? IsDefault, int? SortOrder)
{
    public StatusInput ToInput() => new(Name, Category, Color, IsDefault, SortOrder);
}

/// <summary>Corpo de POST /api/v1/lists. statuses vazio: A Fazer, Em Andamento e Concluído.</summary>
public sealed record CreateListRequest(Guid SpaceId, string? Name, IReadOnlyList<StatusRequest>? Statuses);

/// <summary>Corpo de PATCH /api/v1/lists/{id}. Campo ausente não muda.</summary>
public sealed record UpdateListRequest(string? Name, int? SortOrder);

/// <summary>Corpo de PUT /api/v1/lists/{id}/transitions: a lista completa de regras.</summary>
public sealed record TransitionsRequest(IReadOnlyList<TransitionInput>? Transitions);

// Listas, colunas e transições pela API (#202). Lista e transições são de Owner/Admin, como na tela
// de fluxo de status; colunas, de qualquer chave de escrita, como no quadro.
public static class ListEndpoints
{
    public static RouteGroupBuilder MapListManagement(this RouteGroupBuilder api)
    {
        api.MapPost("/lists", CreateListAsync)
            .WithTags("Listas e status")
            .WithSummary("Cria uma lista")
            .WithDescription("Só Owner/Admin. Sem statuses, a lista nasce com A Fazer (padrão), Em Andamento e Concluído. Com statuses, a coluna com isDefault=true é a padrão (ou a primeira).");

        api.MapPatch("/lists/{id:guid}", UpdateListAsync)
            .WithTags("Listas e status")
            .WithSummary("Renomeia ou reordena uma lista")
            .WithDescription("Só Owner/Admin. Campo ausente não muda.");

        api.MapDelete("/lists/{id:guid}", DeleteListAsync)
            .WithTags("Listas e status")
            .WithSummary("Exclui uma lista vazia")
            .WithDescription("Só Owner/Admin, com confirm=true. 409 se a lista tiver tarefas ativas. As tarefas dela que estão na lixeira são apagadas de vez junto.");

        api.MapPost("/lists/{id:guid}/statuses", CreateStatusAsync)
            .WithTags("Listas e status")
            .WithSummary("Cria uma coluna de status")
            .WithDescription("Chave de leitura e escrita. category: ToDo, InProgress ou Done (padrão ToDo). isDefault=true torna esta a coluna padrão da lista.");

        api.MapPatch("/statuses/{id:guid}", UpdateStatusAsync)
            .WithTags("Listas e status")
            .WithSummary("Edita uma coluna de status")
            .WithDescription("Chave de leitura e escrita. Campo ausente não muda. category só muda em coluna sem tarefas ativas (409). Para trocar a coluna padrão, mande isDefault=true na nova.");

        api.MapDelete("/statuses/{id:guid}", DeleteStatusAsync)
            .WithTags("Listas e status")
            .WithSummary("Exclui uma coluna de status")
            .WithDescription("Chave de leitura e escrita. 409 se a coluna tiver tarefas ativas; a coluna padrão não pode ser excluída. Regras de transição com a coluna saem junto.");

        api.MapGet("/lists/{id:guid}/transitions", ListTransitionsAsync)
            .WithTags("Listas e status")
            .WithSummary("Regras de transição da lista")
            .WithDescription("Vazio: qualquer mudança de status é permitida. Com regras, só os pares listados.");

        api.MapPut("/lists/{id:guid}/transitions", SetTransitionsAsync)
            .WithTags("Listas e status")
            .WithSummary("Troca as regras de transição")
            .WithDescription("Só Owner/Admin. Substitui todas as regras pelas informadas; transitions vazio libera qualquer mudança.");

        return api;
    }

    private static async Task<Results<Created<ListDetailResponse>, ValidationProblem, ProblemHttpResult>> CreateListAsync(
        CreateListRequest body, ClaimsPrincipal user, ListService lists, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await lists.CreateListAsync(user.GetWorkspaceId(), body.SpaceId, body.Name, body.Statuses?.Select(s => s.ToInput()).ToList(), ct);
        return outcome.Status == StructureOutcomeStatus.Ok
            ? TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/lists/{outcome.Value!.Id}", ToResponse(outcome.Value))
            : TypedResults.ValidationProblem(outcome.Errors!);
    }

    private static async Task<Results<Ok<ListDetailResponse>, ValidationProblem, ProblemHttpResult>> UpdateListAsync(
        Guid id, UpdateListRequest body, ClaimsPrincipal user, ListService lists, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await lists.UpdateListAsync(user.GetWorkspaceId(), id, body.Name, body.SortOrder, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteListAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, ListService lists, IntegrationAdminGuard admin, CancellationToken ct)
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
                detail: "Para excluir, chame com confirm=true na query string (DELETE /api/v1/lists/{id}?confirm=true).");
        }

        var outcome = await lists.DeleteListAsync(user.GetWorkspaceId(), id, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.HasActiveTasks => HasTasks($"A lista ainda tem {outcome.ActiveTasks} tarefa(s) ativa(s). Exclua ou mova as tarefas antes."),
            _ => ListNotFound(id),
        };
    }

    private static async Task<Results<Created<StatusDetailResponse>, ValidationProblem, ProblemHttpResult>> CreateStatusAsync(
        Guid id, StatusRequest body, ClaimsPrincipal user, ListService lists, CancellationToken ct)
    {
        var outcome = await lists.CreateStatusAsync(user.GetWorkspaceId(), id, body.ToInput(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/statuses/{outcome.Value!.Id}", ToResponse(outcome.Value)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<StatusDetailResponse>, ValidationProblem, ProblemHttpResult>> UpdateStatusAsync(
        Guid id, StatusRequest body, ClaimsPrincipal user, ListService lists, CancellationToken ct)
    {
        var outcome = await lists.UpdateStatusAsync(user.GetWorkspaceId(), id, body.ToInput(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => StatusNotFound(id),
            StructureOutcomeStatus.HasActiveTasks => HasTasks($"A coluna tem {outcome.ActiveTasks} tarefa(s) ativa(s): mova-as antes de mudar a categoria."),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ValidationProblem, ProblemHttpResult>> DeleteStatusAsync(
        Guid id, ClaimsPrincipal user, ListService lists, CancellationToken ct)
    {
        var outcome = await lists.DeleteStatusAsync(user.GetWorkspaceId(), id, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.NotFound => StatusNotFound(id),
            StructureOutcomeStatus.HasActiveTasks => HasTasks($"A coluna tem {outcome.ActiveTasks} tarefa(s) ativa(s): mova-as antes de excluí-la."),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<IReadOnlyList<TransitionResponse>>, ProblemHttpResult>> ListTransitionsAsync(
        Guid id, ClaimsPrincipal user, ListService lists, CancellationToken ct)
    {
        var transitions = await lists.ListTransitionsAsync(user.GetWorkspaceId(), id, ct);
        return transitions is null ? ListNotFound(id) : TypedResults.Ok(ToResponse(transitions));
    }

    private static async Task<Results<Ok<IReadOnlyList<TransitionResponse>>, ValidationProblem, ProblemHttpResult>> SetTransitionsAsync(
        Guid id, TransitionsRequest body, ClaimsPrincipal user, ListService lists, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await lists.SetTransitionsAsync(user.GetWorkspaceId(), id, body.Transitions ?? [], ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    public static ListDetailResponse ToResponse(TaskList l) =>
        new(l.Id, l.SpaceId, l.Name, l.SortOrder, l.Statuses.OrderBy(s => s.SortOrder).Select(ToResponse).ToList());

    public static StatusDetailResponse ToResponse(TaskStatusDefinition s) => new(s.Id, s.Name, s.Category, s.IsDefault, s.Color, s.SortOrder);

    public static IReadOnlyList<TransitionResponse> ToResponse(IEnumerable<StatusTransition> transitions) =>
        transitions.Select(t => new TransitionResponse(t.Id, t.FromStatusId, t.FromStatus.Name, t.ToStatusId, t.ToStatus.Name)).ToList();

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult HasTasks(string detail) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: "Ainda há tarefas", detail: detail);

    private static ProblemHttpResult ListNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Lista não encontrada", detail: $"Nenhuma lista {id} neste workspace. Consulte GET /api/v1/lists.");

    private static ProblemHttpResult StatusNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Coluna não encontrada", detail: $"Nenhuma coluna de status {id} neste workspace. Consulte GET /api/v1/lists.");
}
