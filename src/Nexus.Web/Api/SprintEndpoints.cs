using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record SprintResponse(
    Guid Id, Guid ListId, string Name, string? Goal, DateOnly StartDate, DateOnly EndDate, SprintStatus Status,
    DateTime CreatedAtUtc, DateTime? StartedAtUtc, DateTime? CompletedAtUtc);

/// <summary>Corpo de POST /lists/{id}/sprints e PATCH /sprints/{id}. No PATCH, campo ausente não muda.</summary>
public sealed record SprintRequest(string? Name, string? Goal, DateOnly? StartDate, DateOnly? EndDate)
{
    public SprintInput ToInput() => new(Name, Goal, StartDate, EndDate);
}

/// <summary>Corpo de PUT /tasks/{idOrCode}/sprint. sprintId null: a tarefa volta ao backlog.</summary>
public sealed record TaskSprintRequest(Guid? SprintId);

// Sprints pela API (#208). Qualquer chave de escrita, como o backlog, onde qualquer membro planeja.
public static class SprintEndpoints
{
    public static RouteGroupBuilder MapSprints(this RouteGroupBuilder api)
    {
        api.MapGet("/lists/{id:guid}/sprints", ListAsync)
            .WithTags("Sprints")
            .WithSummary("Sprints de uma lista")
            .WithDescription("Planejadas e a ativa; includeCompleted=true traz as encerradas também.");

        api.MapPost("/lists/{id:guid}/sprints", CreateAsync)
            .WithTags("Sprints")
            .WithSummary("Cria uma sprint")
            .WithDescription("Chave de leitura e escrita. name até 200, goal até 1000, startDate e endDate (yyyy-MM-dd, término depois do início). Nasce Planned.");

        api.MapPatch("/sprints/{id:guid}", UpdateAsync)
            .WithTags("Sprints")
            .WithSummary("Edita uma sprint")
            .WithDescription("Campo ausente não muda; goal \"\" limpa. Sprint encerrada não é editada.");

        api.MapPost("/sprints/{id:guid}/start", StartAsync)
            .WithTags("Sprints")
            .WithSummary("Inicia uma sprint")
            .WithDescription("Só sprint Planned, e só uma ativa por lista. Grava o ponto zero do burndown.");

        api.MapPost("/sprints/{id:guid}/complete", CompleteAsync)
            .WithTags("Sprints")
            .WithSummary("Encerra a sprint ativa")
            .WithDescription("As tarefas que não estão numa coluna Done voltam ao backlog.");

        api.MapDelete("/sprints/{id:guid}", DeleteAsync)
            .WithTags("Sprints")
            .WithSummary("Exclui uma sprint")
            .WithDescription("Com confirm=true. Só planejada ou encerrada (a ativa, encerre antes). As tarefas dela voltam ao backlog e o burndown sai junto.");

        api.MapPut("/tasks/{idOrCode}/sprint", SetTaskSprintAsync)
            .WithTags("Sprints")
            .WithSummary("Põe uma tarefa numa sprint, ou no backlog")
            .WithDescription("sprintId de uma sprint não encerrada da lista da tarefa; null devolve ao backlog. A tarefa entra no fim.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<SprintResponse>>, ProblemHttpResult>> ListAsync(
        Guid id, bool? includeCompleted, ClaimsPrincipal user, SprintService sprints, CancellationToken ct)
    {
        var result = await sprints.ListAsync(user.GetWorkspaceId(), id, includeCompleted == true, ct);
        return result is null ? ListNotFound(id) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Created<SprintResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        Guid id, SprintRequest body, ClaimsPrincipal user, SprintService sprints, CancellationToken ct)
    {
        var outcome = await sprints.CreateAsync(user.GetWorkspaceId(), id, body.ToInput(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/sprints/{outcome.Value!.Id}", ToResponse(outcome.Value)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<SprintResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, SprintRequest body, ClaimsPrincipal user, SprintService sprints, CancellationToken ct) =>
        Result(await sprints.UpdateAsync(user.GetWorkspaceId(), id, body.ToInput(), ct), id);

    private static async Task<Results<Ok<SprintResponse>, ValidationProblem, ProblemHttpResult>> StartAsync(
        Guid id, ClaimsPrincipal user, SprintService sprints, CancellationToken ct) =>
        Result(await sprints.StartAsync(user.GetWorkspaceId(), id, ct), id);

    private static async Task<Results<Ok<SprintResponse>, ValidationProblem, ProblemHttpResult>> CompleteAsync(
        Guid id, ClaimsPrincipal user, SprintService sprints, CancellationToken ct) =>
        Result(await sprints.CompleteAsync(user.GetWorkspaceId(), id, ct), id);

    private static async Task<Results<NoContent, ValidationProblem, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, SprintService sprints, CancellationToken ct)
    {
        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "As tarefas da sprint voltam ao backlog e o burndown é apagado. Para excluir, chame com confirm=true na query string.");
        }

        var outcome = await sprints.DeleteAsync(user.GetWorkspaceId(), id, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.NotFound => SprintNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<TaskSprintResponse>, ValidationProblem, ProblemHttpResult>> SetTaskSprintAsync(
        string idOrCode, TaskSprintRequest body, ClaimsPrincipal user, SprintService sprints, CancellationToken ct)
    {
        var outcome = await sprints.SetTaskSprintAsync(user.GetWorkspaceId(), idOrCode, body.SprintId, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(new TaskSprintResponse(outcome.Value!.Id, outcome.Value.Code, outcome.Value.SprintId)),
            StructureOutcomeStatus.NotFound => TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Tarefa não encontrada",
                detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12)."),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static Results<Ok<SprintResponse>, ValidationProblem, ProblemHttpResult> Result(StructureOutcome<Sprint> outcome, Guid id) => outcome.Status switch
    {
        StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
        StructureOutcomeStatus.NotFound => SprintNotFound(id),
        _ => TypedResults.ValidationProblem(outcome.Errors!),
    };

    public static SprintResponse ToResponse(Sprint s) => new(
        s.Id, s.TaskListId, s.Name, s.Goal, DateOnly.FromDateTime(s.StartDateUtc), DateOnly.FromDateTime(s.EndDateUtc), s.Status,
        s.CreatedAtUtc, s.StartedAtUtc, s.CompletedAtUtc);

    public static IReadOnlyList<SprintResponse> ToResponse(IEnumerable<Sprint> sprints) => sprints.Select(ToResponse).ToList();

    private static ProblemHttpResult ListNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Lista não encontrada", detail: $"Nenhuma lista {id} neste workspace. Consulte GET /api/v1/lists.");

    private static ProblemHttpResult SprintNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Sprint não encontrada", detail: $"Nenhuma sprint {id} neste workspace.");
}

/// <param name="SprintId">Null: a tarefa está no backlog.</param>
public sealed record TaskSprintResponse(Guid TaskId, string Code, Guid? SprintId);
