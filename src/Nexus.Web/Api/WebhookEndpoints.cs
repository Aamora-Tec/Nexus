using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services.Webhooks;

namespace Nexus.Web.Api;

public sealed record WebhookResponse(
    Guid Id, string Name, string Url, IReadOnlyList<string> Events, bool IsActive, DateTime? PausedAtUtc,
    int ConsecutiveFailures, DateTime CreatedAtUtc, DateTime? LastDeliveryAtUtc);

/// <param name="Secret">whsec_... para validar a assinatura. Só aparece nesta resposta; o Nexus guarda cifrado.</param>
public sealed record WebhookCreatedResponse(WebhookResponse Webhook, string Secret);

public sealed record WebhookDeliveryResponse(
    Guid Id, Guid EventId, string EventType, WebhookDeliveryStatus Status, int Attempts, DateTime CreatedAtUtc,
    DateTime? LastAttemptAtUtc, DateTime? DeliveredAtUtc, int? ResponseStatusCode, string? ResponseSummary);

/// <summary>Corpo de POST /webhooks. events: nomes como task.created.</summary>
public sealed record CreateWebhookRequest(string? Name, string? Url, IReadOnlyList<string>? Events);

/// <summary>Corpo de PATCH /webhooks/{id}: false pausa, true reativa (e zera as falhas seguidas).</summary>
public sealed record UpdateWebhookRequest(bool? IsActive);

// Webhooks de saída pela API (#212), sobre o mesmo WebhookService da aba Integrações: só https
// e endereço público, segredo mostrado uma vez, até 10 por workspace. Tudo aqui é de Owner/Admin,
// inclusive listar, porque a lista mostra para onde os dados do workspace vão.
public static class WebhookEndpoints
{
    public static RouteGroupBuilder MapWebhooks(this RouteGroupBuilder api)
    {
        api.MapGet("/webhooks", ListAsync)
            .WithTags("Webhooks")
            .WithSummary("Lista os webhooks de saída")
            .WithDescription("Só Owner/Admin (chave de leitura e escrita gerada por quem ainda é Owner ou Admin).");

        api.MapPost("/webhooks", CreateAsync)
            .WithTags("Webhooks")
            .WithSummary("Cadastra um webhook")
            .WithDescription("Só Owner/Admin. url https e pública; events com os nomes (task.created, comment.updated...). A resposta traz o segredo whsec_ uma única vez.");

        api.MapPatch("/webhooks/{id:guid}", UpdateAsync)
            .WithTags("Webhooks")
            .WithSummary("Pausa ou reativa um webhook")
            .WithDescription("Só Owner/Admin. isActive=false pausa; true reativa e zera as falhas seguidas.");

        api.MapDelete("/webhooks/{id:guid}", DeleteAsync)
            .WithTags("Webhooks")
            .WithSummary("Exclui um webhook")
            .WithDescription("Só Owner/Admin, com confirm=true. As entregas pendentes não saem mais.");

        api.MapGet("/webhooks/{id:guid}/deliveries", ListDeliveriesAsync)
            .WithTags("Webhooks")
            .WithSummary("Últimas entregas de um webhook")
            .WithDescription("Só Owner/Admin. As 20 mais recentes, com o status HTTP e o começo da resposta.");

        api.MapPost("/webhooks/{id:guid}/test", SendTestAsync)
            .WithTags("Webhooks")
            .WithSummary("Envia um evento ping de teste")
            .WithDescription("Só Owner/Admin. A entrega aparece em /deliveries.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<WebhookResponse>>, ProblemHttpResult>> ListAsync(
        ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        IReadOnlyList<WebhookResponse> response = (await webhooks.ListAsync(user.GetWorkspaceId(), ct)).Select(ToResponse).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Created<WebhookCreatedResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateWebhookRequest body, ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var events = WebhookEventNames.Parse(body.Events ?? [], out var unknown);
        if (unknown.Count > 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["events"] = [$"Eventos desconhecidos: {string.Join(", ", unknown)}. Use: {string.Join(", ", WebhookEventNames.Singles.Select(WebhookEventNames.Of))}."],
            });
        }

        var result = await webhooks.CreateAsync(user.GetWorkspaceId(), body.Name, body.Url, events, user.GetKeyCreatorUserId(), ct, user.GetKeyId());
        return result.Status switch
        {
            WebhookCreateStatus.Created => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/webhooks/{result.Webhook!.Id}",
                new WebhookCreatedResponse(ToResponse(result.Webhook), result.Secret!)),
            WebhookCreateStatus.LimitReached => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Limite de webhooks",
                detail: $"O workspace já tem {WebhookService.MaxWebhooksPerWorkspace} webhooks. Exclua um antes de cadastrar outro."),
            WebhookCreateStatus.PlanDoesNotIncludeApi => TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Webhooks não fazem parte do plano deste workspace",
                detail: "Webhooks de saída estão nos planos Pro e Business."),
            _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { [""] = [result.Error ?? "Webhook inválido."] }),
        };
    }

    private static async Task<Results<Ok<WebhookResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, UpdateWebhookRequest body, ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        if (body.IsActive is not { } active)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["isActive"] = ["Informe isActive: false pausa, true reativa."] });
        }

        var workspaceId = user.GetWorkspaceId();
        if (!await webhooks.SetActiveAsync(workspaceId, id, active, ct))
        {
            return NotFound(id);
        }

        return TypedResults.Ok(ToResponse((await webhooks.ListAsync(workspaceId, ct)).First(w => w.Id == id)));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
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
                detail: "Para excluir, chame com confirm=true na query string. Para só parar os envios, use PATCH com isActive=false.");
        }

        return await webhooks.DeleteAsync(user.GetWorkspaceId(), id, user.GetKeyCreatorUserId(), ct, user.GetKeyId())
            ? TypedResults.NoContent()
            : NotFound(id);
    }

    private static async Task<Results<Ok<IReadOnlyList<WebhookDeliveryResponse>>, ProblemHttpResult>> ListDeliveriesAsync(
        Guid id, ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var workspaceId = user.GetWorkspaceId();
        if ((await webhooks.ListAsync(workspaceId, ct)).All(w => w.Id != id))
        {
            return NotFound(id);
        }

        IReadOnlyList<WebhookDeliveryResponse> response = (await webhooks.ListDeliveriesAsync(workspaceId, id, ct)).Select(ToResponse).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Accepted, ProblemHttpResult>> SendTestAsync(
        Guid id, ClaimsPrincipal user, WebhookService webhooks, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        return await webhooks.SendTestAsync(user.GetWorkspaceId(), id, ct)
            ? TypedResults.Accepted($"{IntegrationApiEndpoints.RoutePrefix}/webhooks/{id}/deliveries")
            : NotFound(id);
    }

    public static WebhookResponse ToResponse(WorkspaceWebhook w) => new(
        w.Id, w.Name, w.Url, WebhookEventNames.NamesOf(w.Events), w.IsActive, w.PausedAtUtc, w.ConsecutiveFailures, w.CreatedAtUtc, w.LastDeliveryAtUtc);

    public static WebhookDeliveryResponse ToResponse(WebhookDelivery d) => new(
        d.Id, d.EventId, d.EventType, d.Status, d.Attempts, d.CreatedAtUtc, d.LastAttemptAtUtc, d.DeliveredAtUtc, d.ResponseStatusCode, d.ResponseSummary);

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult NotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Webhook não encontrado", detail: $"Nenhum webhook {id} neste workspace. Consulte GET /api/v1/webhooks.");
}
