using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Nexus.Domain.Entities;
using Nexus.Web.Services;

namespace Nexus.Web.Api;

public sealed record InviteResponse(Guid Id, string Email, WorkspaceRole Role, DateTime CreatedAtUtc, DateTime ExpiresAtUtc, bool Expired);

/// <param name="EmailSent">false quando o convite foi gravado mas o e-mail não saiu: avise a pessoa por outro canal.</param>
public sealed record InviteCreatedResponse(InviteResponse Invite, bool EmailSent);

/// <summary>Corpo de POST /invites. role: Member (padrão) ou Admin.</summary>
public sealed record InviteRequest(string? Email, WorkspaceRole? Role);

/// <summary>Corpo de PATCH /members/{userId}. role: Member ou Admin.</summary>
public sealed record MemberRoleRequest(WorkspaceRole? Role);

// Membros e convites pela API (#216). Só Owner/Admin, e nunca mexe em Owner: ver MemberService.
public static class MemberEndpoints
{
    public static RouteGroupBuilder MapMembers(this RouteGroupBuilder api)
    {
        api.MapGet("/invites", ListInvitesAsync)
            .WithTags("Membros")
            .WithSummary("Convites pendentes")
            .WithDescription("Só Owner/Admin. Inclui os expirados (expired=true), que podem ser reenviados com POST /invites.");

        api.MapPost("/invites", InviteAsync)
            .WithTags("Membros")
            .WithSummary("Convida uma pessoa")
            .WithDescription("Só Owner/Admin. Manda o e-mail com o link de aceite; a pessoa só entra depois de aceitar. role: Member ou Admin (nunca Owner). Convidar de novo o mesmo e-mail reenvia o convite pendente.");

        api.MapDelete("/invites/{id:guid}", CancelInviteAsync)
            .WithTags("Membros")
            .WithSummary("Cancela um convite pendente")
            .WithDescription("Só Owner/Admin. O link enviado deixa de funcionar.");

        api.MapPatch("/members/{userId}", ChangeRoleAsync)
            .WithTags("Membros")
            .WithSummary("Troca o papel de um membro")
            .WithDescription("Só Owner/Admin. role: Member ou Admin. O papel de um Owner só muda pela tela (403).");

        api.MapDelete("/members/{userId}", RemoveAsync)
            .WithTags("Membros")
            .WithSummary("Remove um membro")
            .WithDescription("Só Owner/Admin, com confirm=true. Owners e quem gerou a chave não são removidos pela API (403). As tarefas atribuídas à pessoa continuam existindo.");

        return api;
    }

    private static async Task<Results<Ok<IReadOnlyList<InviteResponse>>, ProblemHttpResult>> ListInvitesAsync(
        ClaimsPrincipal user, MemberService members, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        IReadOnlyList<InviteResponse> response = (await members.ListInvitesAsync(user.GetWorkspaceId(), ct)).Select(ToResponse).ToList();
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Created<InviteCreatedResponse>, ValidationProblem, ProblemHttpResult>> InviteAsync(
        InviteRequest body, ClaimsPrincipal user, MemberService members, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        var outcome = await members.InviteAsync(user.GetWorkspaceId(), body.Email, body.Role ?? WorkspaceRole.Member, Actor(user), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Created($"{IntegrationApiEndpoints.RoutePrefix}/invites/{outcome.Value!.Id}",
                new InviteCreatedResponse(ToResponse(outcome.Value), EmailSent: outcome.ActiveTasks == 0)),
            StructureOutcomeStatus.TooLarge => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Sem lugar no plano", detail: outcome.ErrorText),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> CancelInviteAsync(
        Guid id, ClaimsPrincipal user, MemberService members, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        return await members.CancelInviteAsync(user.GetWorkspaceId(), id, Actor(user), ct)
            ? TypedResults.NoContent()
            : TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Convite não encontrado", detail: $"Nenhum convite pendente {id} neste workspace.");
    }

    private static async Task<Results<Ok<MemberResponse>, ValidationProblem, ProblemHttpResult>> ChangeRoleAsync(
        string userId, MemberRoleRequest body, ClaimsPrincipal user, MemberService members, IntegrationAdminGuard admin, CancellationToken ct)
    {
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            return Forbidden();
        }

        if (body.Role is not { } role)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Informe role: Member ou Admin."] });
        }

        var outcome = await members.ChangeRoleAsync(user.GetWorkspaceId(), userId, role, Actor(user), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.Ok(ToResponse(outcome.Value!)),
            StructureOutcomeStatus.NotFound => MemberNotFound(userId),
            StructureOutcomeStatus.Forbidden => TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Papel de dono", detail: outcome.ErrorText),
            _ => TypedResults.ValidationProblem(outcome.Errors!),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> RemoveAsync(
        string userId, bool? confirm, ClaimsPrincipal user, MemberService members, IntegrationAdminGuard admin, CancellationToken ct)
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
                detail: "A pessoa perde o acesso a todo o workspace. Para remover, chame com confirm=true na query string.");
        }

        var outcome = await members.RemoveAsync(user.GetWorkspaceId(), userId, Actor(user), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => TypedResults.NoContent(),
            StructureOutcomeStatus.Forbidden => TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Remoção não permitida pela API", detail: outcome.ErrorText),
            _ => MemberNotFound(userId),
        };
    }

    public static MemberActor Actor(ClaimsPrincipal user) => new(user.GetKeyCreatorUserId(), user.GetKeyId());

    public static InviteResponse ToResponse(WorkspaceInvite i) =>
        new(i.Id, i.Email, i.Role, i.CreatedAtUtc, i.ExpiresAtUtc, i.ExpiresAtUtc < DateTime.UtcNow);

    public static MemberResponse ToResponse(WorkspaceMember m) =>
        new(m.UserId, ApiMapping.DisplayNameOf(m.User.DisplayName, m.User.Email), m.User.Email, m.Role);

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: IntegrationAdminGuard.DeniedTitle, detail: IntegrationAdminGuard.DeniedDetail);

    private static ProblemHttpResult MemberNotFound(string userId) => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "Membro não encontrado", detail: $"Nenhum membro {userId} neste workspace. Consulte GET /api/v1/members.");
}
