using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record CustomFieldOptionResponse(Guid Id, string Label);

public sealed record CustomFieldResponse(Guid Id, Guid ListId, string Name, CustomFieldType Type, bool Required, int SortOrder, IReadOnlyList<CustomFieldOptionResponse> Options);

/// <param name="Value">Como guardado: texto, número invariante, data yyyy-MM-dd ou o id da opção. Null: vazio.</param>
/// <param name="OptionLabel">Rótulo da opção escolhida, nos campos Select.</param>
public sealed record TaskCustomFieldResponse(Guid FieldId, string Name, CustomFieldType Type, bool Required, string? Value, string? OptionLabel);

/// <summary>Corpo de POST /lists/{id}/custom-fields.</summary>
public sealed record CreateCustomFieldRequest(string? Name, CustomFieldType Type, bool Required, IReadOnlyList<string>? Options);

/// <summary>Corpo de PATCH /custom-fields/{id}. Campo ausente não muda; options é a lista completa.</summary>
public sealed record UpdateCustomFieldRequest(string? Name, bool? Required, int? SortOrder, IReadOnlyList<CustomFieldOptionInput>? Options);

/// <summary>Corpo de PATCH /tasks/{idOrCode}/custom-fields: fieldId → valor. null ou "" limpa.</summary>
public sealed record TaskCustomFieldsRequest(IReadOnlyDictionary<Guid, string?>? Values);

// Campos personalizados pela API (#206). Gerenciar campo é de Owner/Admin, como na tela de campos;
// preencher numa tarefa vale para qualquer chave de escrita, como no painel da tarefa.
public static class CustomFieldEndpoints
{
    public static RouteGroupBuilder MapCustomFields(this RouteGroupBuilder api)
    {
        api.MapGet("/lists/{id:guid}/custom-fields", ListAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Campos de uma lista")
            .WithDescription("O campo pertence à lista. type: Text, Number, Date ou Select (com options).");

        api.MapPost("/lists/{id:guid}/custom-fields", CreateAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Cria um campo")
            .WithDescription("Só Owner/Admin. name até 200 caracteres. options (só Select): os rótulos, na ordem.");

        api.MapPatch("/custom-fields/{id:guid}", UpdateAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Edita um campo")
            .WithDescription("Só Owner/Admin. O tipo não muda. options é a lista completa: com id mantém ou renomeia, sem id cria, ausente sai (e as tarefas que a usavam ficam com o campo vazio).");

        api.MapDelete("/custom-fields/{id:guid}", DeleteAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Exclui um campo")
            .WithDescription("Só Owner/Admin, com confirm=true. Os valores do campo em todas as tarefas são apagados.");

        api.MapGet("/tasks/{idOrCode}/custom-fields", GetTaskValuesAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Campos de uma tarefa")
            .WithDescription("Todos os campos da lista da tarefa, com o valor (null quando vazio).");

        api.MapPatch("/tasks/{idOrCode}/custom-fields", SetTaskValuesAsync)
            .WithTags("Campos personalizados")
            .WithSummary("Preenche campos de uma tarefa")
            .WithDescription("Chave de leitura e escrita. values: { fieldId: valor }. Só os campos informados mudam; null ou \"\" limpa (campo obrigatório não pode ser limpo). Number com ponto decimal, Date yyyy-MM-dd, Select pelo id ou pelo rótulo da opção.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<CustomFieldResponse>>, ProblemHttpResult>> ListAsync(
        Guid id, ClaimsPrincipal user, CustomFieldService fields, CancellationToken ct)
    {
        var result = await fields.ListAsync(user.GetWorkspaceId(), id, ct);
        return result is null ? ListNotFound(id) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Created<CustomFieldResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        Guid id, CreateCustomFieldRequest body, ClaimsPrincipal user, CustomFieldService fields, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await fields.CreateAsync(user.GetWorkspaceId(), id, body.Name, body.Type, body.Required, body.Options, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/custom-fields/{outcome.Value!.Id}", ToResponse(outcome.Value)),
            StructureOutcomeStatus.NotFound => ListNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<Ok<CustomFieldResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, UpdateCustomFieldRequest body, ClaimsPrincipal user, CustomFieldService fields, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await fields.UpdateAsync(user.GetWorkspaceId(), id, body.Name, body.Required, body.SortOrder, body.Options, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => FieldNotFound(id),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, CustomFieldService fields, IntegrationAdminGuard admin, CancellationToken ct)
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
                detail: "Os valores do campo em todas as tarefas serão apagados. Para excluir, chame com confirm=true na query string.");
        }

        var outcome = await fields.DeleteAsync(user.GetWorkspaceId(), id, ct);
        return outcome.Status == StructureOutcomeStatus.Ok ? TypedResults.NoContent() : FieldNotFound(id);
    }

    private static async Task<Results<Ok<IReadOnlyList<TaskCustomFieldResponse>>, ProblemHttpResult>> GetTaskValuesAsync(
        string idOrCode, ClaimsPrincipal user, CustomFieldService fields, CancellationToken ct)
    {
        var result = await fields.GetTaskValuesAsync(user.GetWorkspaceId(), idOrCode, ct);
        return result is null ? TaskNotFound(idOrCode) : TypedResults.Ok(ToResponse(result));
    }

    private static async Task<Results<Ok<IReadOnlyList<TaskCustomFieldResponse>>, ValidationProblem, ProblemHttpResult>> SetTaskValuesAsync(
        string idOrCode, TaskCustomFieldsRequest body, ClaimsPrincipal user, CustomFieldService fields, CancellationToken ct)
    {
        var outcome = await fields.SetTaskValuesAsync(user.GetWorkspaceId(), idOrCode, body.Values ?? new Dictionary<Guid, string?>(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => TaskNotFound(idOrCode),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    public static CustomFieldResponse ToResponse(CustomFieldDefinition f) =>
        new(f.Id, f.TaskListId, f.Name, f.Type, f.Required, f.SortOrder,
            f.Options.OrderBy(o => o.SortOrder).Select(o => new CustomFieldOptionResponse(o.Id, o.Label)).ToList());

    public static IReadOnlyList<CustomFieldResponse> ToResponse(IEnumerable<CustomFieldDefinition> fields) => fields.Select(ToResponse).ToList();

    public static IReadOnlyList<TaskCustomFieldResponse> ToResponse(IEnumerable<TaskCustomFieldValue> values) =>
        values.Select(v => new TaskCustomFieldResponse(v.Field.Id, v.Field.Name, v.Field.Type, v.Field.Required, v.Value, v.OptionLabel)).ToList();

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult ListNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Lista não encontrada", detail: $"Nenhuma lista {id} neste workspace. Consulte GET /api/v1/lists.");

    private static ProblemHttpResult FieldNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Campo não encontrado", detail: $"Nenhum campo personalizado {id} neste workspace.");

    private static ProblemHttpResult TaskNotFound(string idOrCode) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Tarefa não encontrada",
        detail: $"Nenhuma tarefa \"{idOrCode}\" neste workspace. Use o id ou o código (TASK-12).");
}
