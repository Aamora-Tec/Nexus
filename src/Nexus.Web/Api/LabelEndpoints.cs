using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record LabelResponse(Guid Id, Guid ListId, string Name, string? Description, string Color, int SortOrder);

/// <summary>Corpo de POST /lists/{id}/labels e PATCH /labels/{id}. No PATCH, campo ausente não muda.</summary>
public sealed record LabelRequest(string? Name, string? Color, string? Description, int? SortOrder)
{
    public LabelInput ToInput() => new(Name, Color, Description, SortOrder);
}

/// <summary>Corpo de PUT /tasks/{idOrCode}/labels: o conjunto completo de etiquetas da tarefa.</summary>
public sealed record TaskLabelsRequest(IReadOnlyList<Guid>? LabelIds);

// Etiquetas pela API (#204). Criar, editar e excluir é de Owner/Admin, como na tela de etiquetas;
// aplicar numa tarefa vale para qualquer chave de escrita, como no painel da tarefa.
public static class LabelEndpoints
{
    public static RouteGroupBuilder MapLabels(this RouteGroupBuilder api)
    {
        api.MapGet("/lists/{id:guid}/labels", ListAsync)
            .WithTags("Etiquetas")
            .WithSummary("Etiquetas de uma lista")
            .WithDescription("A etiqueta pertence à lista e só vale para as tarefas dela.");

        api.MapPost("/lists/{id:guid}/labels", CreateAsync)
            .WithTags("Etiquetas")
            .WithSummary("Cria uma etiqueta")
            .WithDescription("Só Owner/Admin. name até 50 caracteres, color #RRGGBB, description até 200.");

        api.MapPatch("/labels/{id:guid}", UpdateAsync)
            .WithTags("Etiquetas")
            .WithSummary("Edita uma etiqueta")
            .WithDescription("Só Owner/Admin. Campo ausente não muda; description \"\" limpa.");

        api.MapDelete("/labels/{id:guid}", DeleteAsync)
            .WithTags("Etiquetas")
            .WithSummary("Exclui uma etiqueta")
            .WithDescription("Só Owner/Admin, com confirm=true. A etiqueta sai de todas as tarefas que a usam.");

        api.MapGet("/tasks/{idOrCode}/labels", GetTaskLabelsAsync)
            .WithTags("Etiquetas")
            .WithSummary("Etiquetas de uma tarefa");

        api.MapPut("/tasks/{idOrCode}/labels", SetTaskLabelsAsync)
            .WithTags("Etiquetas")
            .WithSummary("Troca as etiquetas de uma tarefa")
            .WithDescription("Chave de leitura e escrita. Substitui todas pelas informadas em labelIds (da lista da tarefa); [] tira todas. Atualiza updatedAtUtc da tarefa.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<LabelResponse>>, ProblemHttpResult>> ListAsync(
        Guid id, ClaimsPrincipal user, LabelService labels, CancellationToken ct)
    {
        var result = await labels.ListAsync(user.GetWorkspaceId(), id, ct);
        return result is null ? ListNotFound(id) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Created<LabelResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        Guid id, LabelRequest body, ClaimsPrincipal user, LabelService labels, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await labels.CreateAsync(user.GetWorkspaceId(), id, body.ToInput(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/labels/{outcome.Value!.Id}", ToResponse(outcome.Value)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<LabelResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, LabelRequest body, ClaimsPrincipal user, LabelService labels, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await labels.UpdateAsync(user.GetWorkspaceId(), id, body.ToInput(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => LabelNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, LabelService labels, IntegrationAdminGuard admin, CancellationToken ct)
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
                detail: "A etiqueta sai de todas as tarefas que a usam. Para excluir, chame com confirm=true na query string.");
        }

        var outcome = await labels.DeleteAsync(user.GetWorkspaceId(), id, ct);
        return outcome.Status == StructureOutcomeStatus.Ok ? TypedResults.NoContent() : LabelNotFound(id);
    }

    private static async Task<Results<Ok<IReadOnlyList<LabelResponse>>, ProblemHttpResult>> GetTaskLabelsAsync(
        string idOrCode, ClaimsPrincipal user, LabelService labels, CancellationToken ct)
    {
        var result = await labels.GetTaskLabelsAsync(user.GetWorkspaceId(), idOrCode, ct);
        return result is null ? TaskNotFound(idOrCode) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Ok<IReadOnlyList<LabelResponse>>, ValidationProblem, ProblemHttpResult>> SetTaskLabelsAsync(
        string idOrCode, TaskLabelsRequest body, ClaimsPrincipal user, LabelService labels, CancellationToken ct)
    {
        var outcome = await labels.SetTaskLabelsAsync(user.GetWorkspaceId(), idOrCode, body.LabelIds ?? [], ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => TaskNotFound(idOrCode),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    public static LabelResponse ToResponse(Label l) => new(l.Id, l.TaskListId, l.Name, l.Description, l.Color, l.SortOrder);

    public static IReadOnlyList<LabelResponse> ToResponse(IEnumerable<Label> labels) => labels.Select(ToResponse).ToList();

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult ListNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Lista não encontrada", detail: $"Nenhuma lista {id} neste workspace. Consulte GET /api/v1/lists.");

    private static ProblemHttpResult LabelNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Etiqueta não encontrada", detail: $"Nenhuma etiqueta {id} neste workspace.");

    private static ProblemHttpResult TaskNotFound(string idOrCode) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Tarefa não encontrada",
        detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12).");
}
