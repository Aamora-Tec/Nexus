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

public class SpaceServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid SpaceId, Guid ListId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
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
        db.Spaces.Add(new Space { Id = seed.SpaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações", SortOrder = 0 });
        db.TaskLists.Add(new TaskList { Id = seed.ListId, SpaceId = seed.SpaceId, Name = "Pedidos" });
        db.TaskStatusDefinitions.Add(new TaskStatusDefinition { Id = Guid.NewGuid(), TaskListId = seed.ListId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
        await db.SaveChangesAsync();
        return seed;
    }

    private static ClaimsPrincipal Principal(Guid workspaceId, string creator = "ana", ApiKeyScope scope = ApiKeyScope.ReadWrite) =>
        new(new ClaimsIdentity(
        [
            new Claim(ApiKeyClaims.KeyId, Guid.NewGuid().ToString()),
            new Claim(ApiKeyClaims.WorkspaceId, workspaceId.ToString()),
            new Claim(ApiKeyClaims.KeyName, "ERP"),
            new Claim(ApiKeyClaims.CreatedByUserId, creator),
            new Claim(ApiKeyClaims.Scope, scope.ToString()),
            new Claim(ApiKeyClaims.ApiAccessAllowed, "true"),
            new Claim(ApiKeyClaims.WorkspaceArchived, "false"),
        ], ApiKeyAuthenticationHandler.SchemeName));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory),
            new TrashService(factory), new SpaceService(factory, new AuditLogService(factory)), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static async Task CreateTaskAsync(IDbContextFactory<AppDbContext> factory, Seed seed, string title) =>
        await new WorkItemService(factory, new WorkItemQueryService(factory))
            .CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, title), new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Create_GoesToTheEnd_AndUpdateRenamesAndReorders()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var spaces = new SpaceService(factory);

        var created = await spaces.CreateAsync(seed.WorkspaceId, "  Comercial  ", new SpaceActor("ana"), ct);
        var renamed = await spaces.UpdateAsync(seed.WorkspaceId, created.Space!.Id, "Vendas", -1, ct);

        Assert.Equal("Comercial", created.Space.Name);
        Assert.Equal(1, created.Space.SortOrder);
        Assert.Equal("Vendas", renamed.Space!.Name);
        Assert.Equal(["Vendas", "Operações"], (await spaces.ListAsync(seed.WorkspaceId, ct)).Select(s => s.Name));
        Assert.Equal(SpaceOutcomeStatus.Invalid, (await spaces.CreateAsync(seed.WorkspaceId, " ", new SpaceActor("ana"), ct)).Status);
        Assert.Equal(SpaceOutcomeStatus.Invalid, (await spaces.UpdateAsync(seed.WorkspaceId, seed.SpaceId, new string('a', 201), null, ct)).Status);
    }

    [Fact]
    public async Task SpacesOfAnotherWorkspace_AreNotFound()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var spaces = new SpaceService(factory);

        Assert.Equal(SpaceOutcomeStatus.NotFound, (await spaces.UpdateAsync(seed.OtherWorkspaceId, seed.SpaceId, "x", null, ct)).Status);
        Assert.Equal(SpaceOutcomeStatus.NotFound, (await spaces.DeleteAsync(seed.OtherWorkspaceId, seed.SpaceId, new SpaceActor("ana"), ct)).Status);
        Assert.Empty(await spaces.ListAsync(seed.OtherWorkspaceId, ct));
    }

    [Fact]
    public async Task Delete_RefusesWhileThereAreActiveTasks_ThenTakesTheTrashedOnesAlong()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await CreateTaskAsync(factory, seed, "Pedido 1001");
        var spaces = new SpaceService(factory, new AuditLogService(factory));

        var refused = await spaces.DeleteAsync(seed.WorkspaceId, seed.SpaceId, new SpaceActor("ana"), ct);
        Assert.Equal(SpaceOutcomeStatus.HasActiveTasks, refused.Status);
        Assert.Equal(1, refused.ActiveTasks);

        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);
        Assert.Equal((0, 1), await spaces.CountTasksAsync(seed.SpaceId, ct));
        var deleted = await spaces.DeleteAsync(seed.WorkspaceId, seed.SpaceId, new SpaceActor("ana"), ct);

        Assert.Equal(SpaceOutcomeStatus.Ok, deleted.Status);
        Assert.Equal(1, deleted.PurgedFromTrash);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.Spaces.AnyAsync(s => s.Id == seed.SpaceId, ct));
        Assert.Equal(0, await db.WorkItems.IgnoreQueryFilters().CountAsync(ct));
        Assert.True(await db.AuditLogEntries.AnyAsync(a => a.Action == AuditAction.SpaceDeleted && a.ActorUserId == "ana", ct));
    }

    [Fact]
    public async Task AdminGuard_NeedsWriteKey_FromSomeoneStillOwnerOrAdmin()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var guard = new IntegrationAdminGuard(factory);

        Assert.True(await guard.IsAdminKeyAsync(Principal(seed.WorkspaceId), ct));
        Assert.False(await guard.IsAdminKeyAsync(Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly), ct));
        Assert.False(await guard.IsAdminKeyAsync(Principal(seed.WorkspaceId, creator: "bia"), ct));
        Assert.False(await guard.IsAdminKeyAsync(Principal(seed.OtherWorkspaceId), ct));

        // Rebaixada depois de gerar a chave: a chave perde o poder de administrar na hora.
        await using (var db = factory.CreateDbContext())
        {
            (await db.WorkspaceMembers.SingleAsync(m => m.UserId == "ana", ct)).Role = WorkspaceRole.Member;
            await db.SaveChangesAsync(ct);
        }

        Assert.False(await guard.IsAdminKeyAsync(Principal(seed.WorkspaceId), ct));
    }

    [Fact]
    public async Task Mcp_SpaceTools_FollowTheAdminRule_AndAuditTheKey()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);

        Assert.Contains("Owner ou Admin", (await Assert.ThrowsAsync<McpException>(() => tools.CreateSpace(member, "Comercial", ct))).Message);
        Assert.Contains("só de leitura", (await Assert.ThrowsAsync<McpException>(() => tools.CreateSpace(reader, "Comercial", ct))).Message);

        var created = await tools.CreateSpace(admin, "Comercial", ct);
        Assert.Equal("Vendas", (await tools.UpdateSpace(admin, created.Id, name: "Vendas", ct: ct)).Name);
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteSpace(admin, created.Id, ct: ct))).Message);
        await CreateTaskAsync(factory, seed, "Pedido 1001");
        Assert.Contains("tarefa(s) ativa(s)", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteSpace(admin, seed.SpaceId, confirm: true, ct))).Message);
        Assert.Contains("excluído", await tools.DeleteSpace(admin, created.Id, confirm: true, ct));

        await using var db = factory.CreateDbContext();
        var audit = await db.AuditLogEntries.Where(a => a.Action == AuditAction.SpaceCreated).SingleAsync(ct);
        Assert.Equal(Guid.Parse(admin.FindFirstValue(ApiKeyClaims.KeyId)!), audit.ActorApiKeyId);
    }
}
