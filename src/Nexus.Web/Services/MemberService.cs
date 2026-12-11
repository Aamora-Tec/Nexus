using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services;

/// <summary>Quem age pela API: a conta que gerou a chave e a própria chave.</summary>
public sealed record MemberActor(string? UserId, Guid? ApiKeyId);

// Membros e convites pela API e pelo MCP (#216). Reaproveita o WorkspaceInviteService: convidar
// manda o e-mail com o link de aceite, e ninguém entra no workspace sem aceitar. As regras são
// mais estreitas que as da tela, porque uma chave vazada não pode tomar o workspace: a API nunca
// cria, promove, rebaixa nem remove um Owner, e a chave não remove quem a gerou.
public class MemberService(
    IDbContextFactory<AppDbContext> dbFactory,
    WorkspaceInviteService invites,
    AuditLogService audit,
    IConfiguration configuration,
    Billing.BillingService? billing = null)
{
    public async Task<IReadOnlyList<WorkspaceInvite>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default) =>
        await invites.GetPendingAsync(workspaceId);

    public async Task<StructureOutcome<WorkspaceInvite>> InviteAsync(Guid workspaceId, string? email, WorkspaceRole role, MemberActor actor, CancellationToken ct = default)
    {
        var address = email?.Trim() ?? "";
        if (address.Length is 0 or > 256 || !MailAddress.TryCreate(address, out var parsed) || parsed.Address != address)
        {
            return Invalid<WorkspaceInvite>("email", "Informe um e-mail válido.");
        }

        if (role == WorkspaceRole.Owner)
        {
            return Invalid<WorkspaceInvite>("role", "Pela API só se convida como Member ou Admin. Dono se define na tela.");
        }

        // O link de aceite vai por e-mail: sem endereço público configurado, ele sairia montado a
        // partir da requisição, que numa chamada de API não tem página por trás.
        if (string.IsNullOrWhiteSpace(configuration["PUBLIC_BASE_URL"]))
        {
            return Invalid<WorkspaceInvite>("", "Esta instalação não tem PUBLIC_BASE_URL configurado; convide pela tela.");
        }

        string workspaceName;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            workspaceName = await db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.Name).FirstAsync(ct);
        }

        var outcome = await invites.CreateAndSendAsync(workspaceId, workspaceName, address, role, actor.UserId);
        switch (outcome.Status)
        {
            case InviteSendStatus.AlreadyMember:
                return Invalid<WorkspaceInvite>("email", "Essa pessoa já é membro do workspace.");
            case InviteSendStatus.PlanLimitReached:
                return new(StructureOutcomeStatus.TooLarge, Errors: new Dictionary<string, string[]>
                {
                    [""] = [$"O plano do workspace não tem mais lugar (convites pendentes contam). Cancele um convite ou mude de plano."],
                });
        }

        await audit.LogAsync(actor.UserId, AuditAction.WorkspaceInviteSent, address, $"workspace={workspaceId};role={role}", ct, actor.ApiKeyId);
        var invite = (await invites.GetPendingAsync(workspaceId)).First(i => i.Email.Equals(address, StringComparison.OrdinalIgnoreCase));
        return new(StructureOutcomeStatus.Ok, invite, ActiveTasks: outcome.Status == InviteSendStatus.SentWithoutEmail ? 1 : 0);
    }

    public async Task<bool> CancelInviteAsync(Guid workspaceId, Guid inviteId, MemberActor actor, CancellationToken ct = default)
    {
        if (!await invites.CancelAsync(inviteId, workspaceId))
        {
            return false;
        }

        await audit.LogAsync(actor.UserId, AuditAction.WorkspaceInviteCanceled, inviteId.ToString(), $"workspace={workspaceId}", ct, actor.ApiKeyId);
        return true;
    }

    public async Task<StructureOutcome<WorkspaceMember>> ChangeRoleAsync(Guid workspaceId, string userId, WorkspaceRole role, MemberActor actor, CancellationToken ct = default)
    {
        if (role == WorkspaceRole.Owner)
        {
            return Invalid<WorkspaceMember>("role", "Pela API o papel vai só para Member ou Admin. Dono se define na tela.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var member = await db.WorkspaceMembers.Include(m => m.User).FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId, ct);
        if (member is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (member.Role == WorkspaceRole.Owner)
        {
            return new(StructureOutcomeStatus.Forbidden, member, Errors: new Dictionary<string, string[]> { [""] = ["O papel de um dono só muda pela tela."] });
        }

        if (member.Role != role)
        {
            member.Role = role;
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor.UserId, AuditAction.WorkspaceMemberRoleChanged, member.Id.ToString(), $"workspace={workspaceId};newRole={role}", ct, actor.ApiKeyId);
        }

        return new(StructureOutcomeStatus.Ok, member);
    }

    public async Task<StructureOutcome<WorkspaceMember>> RemoveAsync(Guid workspaceId, string userId, MemberActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var member = await db.WorkspaceMembers.Include(m => m.User).FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId, ct);
        if (member is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (member.Role == WorkspaceRole.Owner)
        {
            return new(StructureOutcomeStatus.Forbidden, member, Errors: new Dictionary<string, string[]> { [""] = ["Um dono só é removido pela tela."] });
        }

        if (member.UserId == actor.UserId)
        {
            return new(StructureOutcomeStatus.Forbidden, member, Errors: new Dictionary<string, string[]> { [""] = ["A chave não remove quem a gerou. Para sair do workspace, use a tela."] });
        }

        db.WorkspaceMembers.Remove(member);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor.UserId, AuditAction.WorkspaceMemberRemoved, member.Id.ToString(), $"workspace={workspaceId};removedUserId={member.UserId}", ct, actor.ApiKeyId);
        if (billing is not null)
        {
            await billing.SyncSeatsAsync(workspaceId, ct);
        }

        return new(StructureOutcomeStatus.Ok, member);
    }

    private static StructureOutcome<T> Invalid<T>(string field, string message) =>
        new(StructureOutcomeStatus.Invalid, Errors: new Dictionary<string, string[]> { [field] = [message] });
}
