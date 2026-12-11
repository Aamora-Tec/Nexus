using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Api;
using Nexus.Web.Mcp;
using Nexus.Web.Services;

namespace Nexus.Web.Tests;

public class TimeAndCheckinApiTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.AddRange(
            new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" },
            new ApplicationUser { Id = "bia", UserName = "bia", Email = "bia@acme.com.br", DisplayName = "Bia" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.AddRange(
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Admin, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "bia", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return seed;
    }

    private static ClaimsPrincipal Principal(Guid workspaceId, string creator = "ana", ApiKeyScope scope = ApiKeyScope.ReadWrite, Guid? keyId = null) =>
        new(new ClaimsIdentity(
        [
            new Claim(ApiKeyClaims.KeyId, (keyId ?? Guid.NewGuid()).ToString()),
            new Claim(ApiKeyClaims.WorkspaceId, workspaceId.ToString()),
            new Claim(ApiKeyClaims.KeyName, "ERP"),
            new Claim(ApiKeyClaims.CreatedByUserId, creator),
            new Claim(ApiKeyClaims.Scope, scope.ToString()),
            new Claim(ApiKeyClaims.ApiAccessAllowed, "true"),
            new Claim(ApiKeyClaims.WorkspaceArchived, "false"),
        ], ApiKeyAuthenticationHandler.SchemeName));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory, null, new AuditLogService(factory)),
            new CommentService(factory), new TrashService(factory), new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory),
            new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory),
            TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static readonly DateTime Yesterday = DateTime.UtcNow.Date.AddDays(-1);

    [Fact]
    public async Task TimeEntries_MemberKeyEditsOnlyItsOwn_AdminKeyEditsAnyone()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var adminKey = Guid.NewGuid();
        var admin = Principal(seed.WorkspaceId, keyId: adminKey);
        var member = Principal(seed.WorkspaceId, creator: "bia");

        var biaEntry = await tools.LogTimeEntry(admin, "bia", Yesterday, 2m, comment: "Reunião", ct: ct);
        var anaEntry = await tools.LogTimeEntry(admin, "ana", Yesterday, 1m, ct: ct);
        Assert.Equal(2, (await tools.ListTimeEntries(member, Yesterday, Yesterday, ct: ct)).Count);

        var edited = await tools.UpdateTimeEntry(member, biaEntry.Id, hours: 3.5m, ct: ct);
        Assert.Equal(3.5m, edited.Hours);
        Assert.Equal("Reunião", edited.Comment);
        Assert.Contains("Owner ou Admin", (await Assert.ThrowsAsync<McpException>(() => tools.UpdateTimeEntry(member, anaEntry.Id, hours: 5m, ct: ct))).Message);
        await Assert.ThrowsAsync<McpException>(() => tools.UpdateTimeEntry(member, biaEntry.Id, hours: 30m, ct: ct));

        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteTimeEntry(admin, biaEntry.Id, ct: ct))).Message);
        Assert.Equal("Lançamento excluído.", await tools.DeleteTimeEntry(admin, biaEntry.Id, confirm: true, ct));
        await using var db = factory.CreateDbContext();
        Assert.Equal(adminKey, (await db.AuditLogEntries.SingleAsync(a => a.Action == AuditAction.TimeEntryDeletedByAdmin, ct)).ActorApiKeyId);
        Assert.Contains("não encontrado", (await Assert.ThrowsAsync<McpException>(() => tools.UpdateTimeEntry(Principal(seed.OtherWorkspaceId), anaEntry.Id, hours: 1m, ct: ct))).Message);
    }

    [Fact]
    public async Task TimeEntries_ReadOnlyKeyOnlyLists()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);
        var entry = await tools.LogTimeEntry(Principal(seed.WorkspaceId), "ana", Yesterday, 1m, ct: ct);

        Assert.Single(await tools.ListTimeEntries(reader, Yesterday, Yesterday, ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.LogTimeEntry(reader, "ana", Yesterday, 1m, ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.UpdateTimeEntry(reader, entry.Id, hours: 2m, ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.DeleteTimeEntry(reader, entry.Id, confirm: true, ct));
    }

    [Fact]
    public async Task Checkins_EditKeepsTheWeek_AndOnlyAdminsEditOrDelete()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var keyId = Guid.NewGuid();
        var admin = Principal(seed.WorkspaceId, keyId: keyId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var posted = await tools.PostCheckin(admin, CheckinPerception.OnTrack, finished: "Módulo de pedidos", ct: ct);

        await Assert.ThrowsAsync<McpException>(() => tools.UpdateCheckin(member, posted.Id, perception: CheckinPerception.AtRisk, ct: ct));
        var edited = await tools.UpdateCheckin(admin, posted.Id, perception: CheckinPerception.AtRisk, observations: "Fornecedor atrasou", ct: ct);
        Assert.Equal(CheckinPerception.AtRisk, edited.Perception);
        Assert.Equal("Módulo de pedidos", edited.Finished);
        Assert.Equal(posted.WeekStartUtc, edited.WeekStartUtc);
        await Assert.ThrowsAsync<McpException>(() => tools.UpdateCheckin(admin, posted.Id, finished: "", inProgress: "", nextSteps: "", ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.UpdateCheckin(Principal(seed.OtherWorkspaceId), posted.Id, perception: CheckinPerception.Frozen, ct: ct));

        await Assert.ThrowsAsync<McpException>(() => tools.DeleteCheckin(member, posted.Id, confirm: true, ct));
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteCheckin(admin, posted.Id, ct: ct))).Message);
        Assert.Equal("Check-in excluído.", await tools.DeleteCheckin(admin, posted.Id, confirm: true, ct));
        Assert.Empty(await tools.ListCheckins(admin, ct));
        await using var db = factory.CreateDbContext();
        Assert.Equal(keyId, (await db.AuditLogEntries.SingleAsync(a => a.Action == AuditAction.CheckinDeleted, ct)).ActorApiKeyId);
    }
}
