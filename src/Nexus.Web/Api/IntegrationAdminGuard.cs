using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Api;

// Ações que na tela são só de Owner/Admin (spaces, webhooks, membros) também são, pela API e pelo
// MCP: a chave precisa ser de leitura e escrita e quem a gerou precisa continuar Owner ou Admin
// do workspace. Verificado a cada chamada, porque o papel pode ter mudado depois de a chave nascer.
public class IntegrationAdminGuard(IDbContextFactory<AppDbContext> dbFactory)
{
    public const string DeniedTitle = "Ação de administrador";
    public const string DeniedDetail =
        "Esta ação é só de Owner ou Admin do workspace. Use uma chave de leitura e escrita gerada por um Owner ou Admin; se o papel de quem gerou a chave mudou, gere outra.";

    public async Task<bool> IsAdminKeyAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        var creatorId = user.GetKeyCreatorUserId();
        if (!user.CanWrite() || creatorId is null)
        {
            return false;
        }

        var workspaceId = user.GetWorkspaceId();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.WorkspaceMembers.AnyAsync(
            m => m.WorkspaceId == workspaceId && m.UserId == creatorId && (m.Role == WorkspaceRole.Owner || m.Role == WorkspaceRole.Admin), ct);
    }
}
