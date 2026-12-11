using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

/// <summary>Tarefa na lixeira: a tarefa como estava, mais quando e por quem foi excluída.</summary>
public sealed record TrashedTaskResponse(TaskResponse Task, DateTime DeletedAtUtc, string? DeletedBy, DateTime PurgeAfterUtc);

// Exclusão de tarefa pela API (#198). Excluir manda para a lixeira; dá para restaurar até o job
// de retenção apagar de vez. confirm=true é obrigatório para um script não excluir por engano.
public static class TrashEndpoints
{
    public static RouteGroupBuilder MapTrash(this RouteGroupBuilder api)
    {
        api.MapDelete("/tasks/{idOrCode}", DeleteAsync)
            .WithTags("Tarefas")
            .WithSummary("Exclui uma tarefa (vai para a lixeira)")
            .WithDescription("Exige chave de leitura e escrita e confirm=true na query string. A tarefa vai para a lixeira do workspace e pode ser restaurada por 30 dias; depois é apagada de vez, com comentários e anexos. Dispara task.deleted.");

        api.MapGet("/trash", ListAsync)
            .WithTags("Tarefas")
            .WithSummary("Lista a lixeira")
            .WithDescription("Tarefas excluídas do workspace, da mais recente para a mais antiga, com a data em que serão apagadas de vez.");

        api.MapPost("/tasks/{idOrCode}/restore", RestoreAsync)
            .WithTags("Tarefas")
            .WithSummary("Restaura uma tarefa da lixeira")
            .WithDescription("Exige chave de leitura e escrita. Se outra tarefa ativa já usa a mesma externalReference, a restaurada volta sem ela. Dispara task.restored.");

        return api;
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string idOrCode, bool? confirm, ClaimsPrincipal user, TrashService trash, CancellationToken ct)
    {
        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "Para excluir, chame com confirm=true na query string (DELETE /api/v1/tasks/TASK-12?confirm=true).");
        }

        var outcome = await trash.DeleteAsync(user.GetWorkspaceId(), idOrCode, Actor(user), ct);
        return outcome.Status == TrashOutcomeStatus.NotFound ? TaskNotFound(idOrCode) : TypedResults.NoContent();
    }

    private static async Task<Ok<IReadOnlyList<TrashedTaskResponse>>> ListAsync(
        ClaimsPrincipal user, TrashService trash, IConfiguration configuration, HttpContext http, CancellationToken ct)
    {
        var items = await trash.ListAsync(user.GetWorkspaceId(), ct);
        var retention = RetentionDays(configuration);
        var baseUrl = configuration["PUBLIC_BASE_URL"];
        IReadOnlyList<TrashedTaskResponse> response = items.Select(i => ToResponse(i, baseUrl, retention)).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Ok<TaskResponse>, ProblemHttpResult>> RestoreAsync(
        string idOrCode, ClaimsPrincipal user, TrashService trash, IConfiguration configuration, CancellationToken ct)
    {
        var outcome = await trash.RestoreAsync(user.GetWorkspaceId(), idOrCode, Actor(user), ct);
        return outcome.Status == TrashOutcomeStatus.NotFound
            ? TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Tarefa não está na lixeira",
                detail: $"Nenhuma tarefa \"{idOrCode}\" na lixeira deste workspace. Consulte GET /api/v1/trash.")
            : TypedResults.Ok(ApiMapping.ToResponse(outcome.Item!, configuration["PUBLIC_BASE_URL"]));
    }

    public static int RetentionDays(IConfiguration configuration) =>
        configuration.GetValue("TRASH_RETENTION_DAYS", TrashService.DefaultRetentionDays);

    public static TrashedTaskResponse ToResponse(WorkItem item, string? baseUrl, int retentionDays) =>
        new(ApiMapping.ToResponse(item, baseUrl), item.DeletedAtUtc!.Value, item.DeletedByName, item.DeletedAtUtc.Value.AddDays(retentionDays));

    public static TrashActor Actor(ClaimsPrincipal user, string prefix = "Integração") =>
        new(user.GetKeyCreatorUserId(), $"{prefix} \"{user.GetKeyName()}\"", user.GetKeyId());

    private static ProblemHttpResult TaskNotFound(string idOrCode) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Tarefa não encontrada",
        detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12).");
}
