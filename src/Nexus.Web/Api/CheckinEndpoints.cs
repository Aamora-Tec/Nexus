using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record CheckinResponse(
    Guid Id,
    DateTime WeekStartUtc,
    CheckinPerception Perception,
    string Finished,
    string InProgress,
    string NextSteps,
    string Observations,
    string? AuthorName,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc);

/// <summary>Corpo de POST /api/v1/checkins. A semana é a da data informada (segunda a domingo).</summary>
public sealed record CheckinRequest(
    DateTime WeekDate,
    CheckinPerception Perception,
    string? Finished,
    string? InProgress,
    string? NextSteps,
    string? Observations);

/// <summary>Corpo de PATCH /api/v1/checkins/{id}. Campo ausente não muda; a semana não muda.</summary>
public sealed record CheckinUpdateRequest(
    CheckinPerception? Perception,
    string? Finished,
    string? InProgress,
    string? NextSteps,
    string? Observations);

// Check-ins pela API (#79): um painel externo lê a percepção da semana; um assistente redige o
// check-in a partir do quadro. Salvar na mesma semana edita o existente, como na tela.
public static class CheckinEndpoints
{
    public static RouteGroupBuilder MapCheckins(this RouteGroupBuilder api)
    {
        api.MapGet("/checkins", ListAsync)
            .WithTags("Check-in")
            .WithSummary("Lista os check-ins semanais")
            .WithDescription("Do mais recente para o mais antigo, até 26 semanas.");

        api.MapPost("/checkins", SaveAsync)
            .WithTags("Check-in")
            .WithSummary("Registra ou atualiza o check-in de uma semana")
            .WithDescription("Exige chave de leitura e escrita. perception: OnTrack, Frozen, OffTrack ou AtRisk. Pelo menos um de finished, inProgress ou nextSteps.");

        api.MapPatch("/checkins/{id:guid}", UpdateAsync)
            .WithTags("Check-in")
            .WithSummary("Edita um check-in")
            .WithDescription("Só Owner/Admin, como a tela de check-in. Campo ausente não muda; a semana não muda.");

        api.MapDelete("/checkins/{id:guid}", DeleteAsync)
            .WithTags("Check-in")
            .WithSummary("Exclui um check-in")
            .WithDescription("Só Owner/Admin, com confirm=true. Vai ao log de auditoria.");

        return api;
    }

    private static async Task<Results<Ok<CheckinResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id, CheckinUpdateRequest body, ClaimsPrincipal user, CheckinService checkins, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return AdminOnly();
        }

        var result = await checkins.UpdateAsync(user.GetWorkspaceId(), id, body.Perception, body.Finished, body.InProgress, body.NextSteps, body.Observations,
            user.GetKeyCreatorUserId(), ct);
        return result.Status switch
        {
            CheckinSaveStatus.Created or CheckinSaveStatus.Updated => TypedResults.Ok(ToResponse((await checkins.GetAsync(user.GetWorkspaceId(), id, ct))!)),
            _ when result.Error is null => CheckinNotFound(id),
            _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { [""] = [result.Error] }),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id, bool? confirm, ClaimsPrincipal user, CheckinService checkins, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return AdminOnly();
        }

        if (confirm != true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmação obrigatória",
                detail: "Para excluir o check-in, chame com confirm=true na query string.");
        }

        return await checkins.DeleteAsync(user.GetWorkspaceId(), id, user.GetKeyCreatorUserId(), user.GetKeyId(), ct)
            ? TypedResults.NoContent()
            : CheckinNotFound(id);
    }

    private static ProblemHttpResult AdminOnly() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult CheckinNotFound(Guid id) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Check-in não encontrado", detail: $"Nenhum check-in {id} neste workspace. Consulte GET /api/v1/checkins.");

    private static async Task<Ok<IReadOnlyList<CheckinResponse>>> ListAsync(ClaimsPrincipal user, CheckinService checkins, CancellationToken ct)
    {
        var list = await checkins.ListAsync(user.GetWorkspaceId(), ct: ct);
        IReadOnlyList<CheckinResponse> response = list.Select(ToResponse).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Ok<CheckinResponse>, Created<CheckinResponse>, ValidationProblem>> SaveAsync(
        CheckinRequest body, ClaimsPrincipal user, CheckinService checkins, CancellationToken ct)
    {
        var result = await checkins.SaveAsync(user.GetWorkspaceId(),
            new CheckinInput(body.WeekDate, body.Perception, body.Finished, body.InProgress, body.NextSteps, body.Observations),
            user.GetKeyCreatorUserId(), ct);
        return result.Status switch
        {
            CheckinSaveStatus.Created => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/checkins/{result.Checkin!.Id}", ToResponse(result.Checkin)),
            CheckinSaveStatus.Updated => TypedResults.Ok(ToResponse(result.Checkin!)),
            _ => TypedResults.ValidationProblem(new Dictionary<string, string[]> { [""] = [result.Error ?? "Check-in inválido."] }),
        };
    }

    public static CheckinResponse ToResponse(WorkspaceCheckin c) => new(
        c.Id, c.WeekStartUtc, c.Perception, c.Finished, c.InProgress, c.NextSteps, c.Observations,
        c.Author is null ? null : ApiMappingNames.DisplayNameOf(c.Author), c.CreatedAtUtc, c.UpdatedAtUtc);
}
