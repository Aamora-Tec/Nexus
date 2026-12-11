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

public class WebhookApiTests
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
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Owner, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "bia", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.OtherWorkspaceId, UserId = "ana", Role = WorkspaceRole.Owner, JoinedAtUtc = DateTime.UtcNow });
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
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory),
            new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    [Fact]
    public void EventNames_RoundTrip_AndUnknownOnesAreReported()
    {
        var events = WebhookEventNames.Parse(["task.created", "comment.deleted", " task.deleted ", "task.exploded"], out var unknown);

        Assert.Equal(WebhookEvents.TaskCreated | WebhookEvents.CommentDeleted | WebhookEvents.TaskDeleted, events);
        Assert.Equal(["task.exploded"], unknown);
        Assert.Equal(["task.created", "comment.deleted", "task.deleted"], WebhookEventNames.NamesOf(events));
        Assert.Equal(WebhookEvents.All, WebhookEventNames.Parse(WebhookEventNames.NamesOf(WebhookEvents.All), out _));
    }

    [Fact]
    public async Task Mcp_CreateShowsTheSecretOnce_ThenPauseTestAndDelete()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var keyId = Guid.NewGuid();
        var owner = Principal(seed.WorkspaceId, keyId: keyId);

        var created = await tools.CreateWebhook(owner, "ERP", "https://erp.acme.com.br/nexus", ["task.created", "task.deleted"], ct);

        Assert.StartsWith("whsec_", created.Secret);
        Assert.Equal(["task.created", "task.deleted"], created.Webhook.Events);
        var listed = Assert.Single(await tools.ListWebhooks(owner, ct));
        Assert.Equal("https://erp.acme.com.br/nexus", listed.Url);

        Assert.False((await tools.SetWebhookActive(owner, created.Webhook.Id, false, ct)).IsActive);
        Assert.True((await tools.SetWebhookActive(owner, created.Webhook.Id, true, ct)).IsActive);
        Assert.Contains("Ping", await tools.TestWebhook(owner, created.Webhook.Id, ct));
        Assert.Equal("ping", Assert.Single(await tools.ListWebhookDeliveries(owner, created.Webhook.Id, ct)).EventType);

        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteWebhook(owner, created.Webhook.Id, ct: ct))).Message);
        Assert.Equal("Webhook excluído.", await tools.DeleteWebhook(owner, created.Webhook.Id, confirm: true, ct));

        await using var db = factory.CreateDbContext();
        var audit = await db.AuditLogEntries.AsNoTracking()
            .Where(a => a.Action == AuditAction.WorkspaceWebhookCreated || a.Action == AuditAction.WorkspaceWebhookDeleted)
            .ToListAsync(ct);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a => Assert.Equal(keyId, a.ActorApiKeyId));
    }

    [Fact]
    public async Task Mcp_WebhooksAreForAdmins_EvenToList_AndFollowTheUrlRules()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var owner = Principal(seed.WorkspaceId);

        await Assert.ThrowsAsync<McpException>(() => tools.ListWebhooks(Principal(seed.WorkspaceId, creator: "bia"), ct));
        await Assert.ThrowsAsync<McpException>(() => tools.ListWebhooks(Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly), ct));
        await Assert.ThrowsAsync<McpException>(() => tools.CreateWebhook(owner, "Local", "http://localhost:5000/hook", ["task.created"], ct));
        await Assert.ThrowsAsync<McpException>(() => tools.CreateWebhook(owner, "Interno", "https://192.168.0.10/hook", ["task.created"], ct));
        Assert.Contains("task.exploded", (await Assert.ThrowsAsync<McpException>(() => tools.CreateWebhook(owner, "ERP", "https://erp.acme.com.br/a", ["task.exploded"], ct))).Message);
        await Assert.ThrowsAsync<McpException>(() => tools.CreateWebhook(owner, "ERP", "https://erp.acme.com.br/a", [], ct));

        var foreign = await tools.CreateWebhook(Principal(seed.OtherWorkspaceId), "Outro", "https://outro.com.br/a", ["task.created"], ct);
        Assert.Empty(await tools.ListWebhooks(owner, ct));
        await Assert.ThrowsAsync<McpException>(() => tools.SetWebhookActive(owner, foreign.Webhook.Id, false, ct));
        await Assert.ThrowsAsync<McpException>(() => tools.DeleteWebhook(owner, foreign.Webhook.Id, confirm: true, ct));
        await Assert.ThrowsAsync<McpException>(() => tools.ListWebhookDeliveries(owner, foreign.Webhook.Id, ct));
    }
}
