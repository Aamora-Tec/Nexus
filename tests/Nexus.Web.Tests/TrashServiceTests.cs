using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Api;
using Nexus.Web.Mcp;
using Nexus.Web.Services;
using Nexus.Web.Services.Webhooks;

namespace Nexus.Web.Tests;

public class TrashServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid ListId, Guid TodoId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.Add(new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Owner, JoinedAtUtc = DateTime.UtcNow });
        var spaceId = Guid.NewGuid();
        db.Spaces.Add(new Space { Id = spaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações" });
        db.TaskLists.Add(new TaskList { Id = seed.ListId, SpaceId = spaceId, Name = "Pedidos" });
        db.TaskStatusDefinitions.Add(new TaskStatusDefinition { Id = seed.TodoId, TaskListId = seed.ListId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
        await db.SaveChangesAsync();
        return seed;
    }

    private static WorkItemService Tasks(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new WorkItemQueryService(factory));

    private static async Task<WorkItem> CreateTaskAsync(IDbContextFactory<AppDbContext> factory, Seed seed, string title = "Pedido 1001", string? externalReference = null)
    {
        var outcome = await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, title, ExternalReference: externalReference),
            new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken);
        return outcome.Item!;
    }

    private static ClaimsPrincipal Principal(Guid workspaceId, Guid keyId, ApiKeyScope scope = ApiKeyScope.ReadWrite) =>
        new(new ClaimsIdentity(
        [
            new Claim(ApiKeyClaims.KeyId, keyId.ToString()),
            new Claim(ApiKeyClaims.WorkspaceId, workspaceId.ToString()),
            new Claim(ApiKeyClaims.KeyName, "ERP"),
            new Claim(ApiKeyClaims.CreatedByUserId, "ana"),
            new Claim(ApiKeyClaims.Scope, scope.ToString()),
            new Claim(ApiKeyClaims.ApiAccessAllowed, "true"),
            new Claim(ApiKeyClaims.WorkspaceArchived, "false"),
        ], ApiKeyAuthenticationHandler.SchemeName));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory) =>
        new(factory, Tasks(factory), new CheckinService(factory), new CommentService(factory),
            new TrashService(factory, new AuditLogService(factory)), new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    [Fact]
    public async Task Delete_HidesTheTaskEverywhere_AndRestoreBringsItBack()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var task = await CreateTaskAsync(factory, seed);
        var trash = new TrashService(factory);

        var deleted = await trash.DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);

        Assert.Equal(TrashOutcomeStatus.Ok, deleted.Status);
        Assert.Equal("Ana", deleted.Item!.DeletedByName);
        Assert.Null(await Tasks(factory).GetAsync(seed.WorkspaceId, "TASK-1", ct));
        Assert.Equal(0, (await Tasks(factory).ListAsync(seed.WorkspaceId, new WorkItemListFilter(null, null, null, null, 1, 50), ct)).Total);
        Assert.Equal(task.Id, Assert.Single(await trash.ListAsync(seed.WorkspaceId, ct)).Id);
        Assert.Equal(TrashOutcomeStatus.NotFound, (await trash.DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct)).Status);

        var restored = await trash.RestoreAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);

        Assert.Equal(TrashOutcomeStatus.Ok, restored.Status);
        Assert.NotNull(await Tasks(factory).GetAsync(seed.WorkspaceId, "TASK-1", ct));
        Assert.Empty(await trash.ListAsync(seed.WorkspaceId, ct));
    }

    [Fact]
    public async Task AnotherWorkspace_CannotDeleteListOrRestore()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var task = await CreateTaskAsync(factory, seed);
        var trash = new TrashService(factory);

        Assert.Equal(TrashOutcomeStatus.NotFound, (await trash.DeleteAsync(seed.OtherWorkspaceId, task.Id.ToString(), new TrashActor(null, "x"), ct)).Status);
        await trash.DeleteAsync(seed.WorkspaceId, task.Id.ToString(), new TrashActor("ana", ""), ct);
        Assert.Empty(await trash.ListAsync(seed.OtherWorkspaceId, ct));
        Assert.Equal(TrashOutcomeStatus.NotFound, (await trash.RestoreAsync(seed.OtherWorkspaceId, task.Id.ToString(), new TrashActor(null, "x"), ct)).Status);
    }

    [Fact]
    public async Task Restore_ClearsTheExternalReference_WhenAnotherTaskTookIt()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await CreateTaskAsync(factory, seed, externalReference: "PEDIDO-1001");
        var trash = new TrashService(factory);
        await trash.DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);

        // O ERP reenviou: com a primeira na lixeira, a referência está livre e vira TASK-2.
        var again = await CreateTaskAsync(factory, seed, "Pedido 1001 (reenvio)", "PEDIDO-1001");
        var restored = await trash.RestoreAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);

        Assert.Equal("TASK-2", again.Code);
        Assert.Equal(TrashOutcomeStatus.OkExternalReferenceCleared, restored.Status);
        Assert.Null(restored.Item!.ExternalReference);
    }

    [Fact]
    public async Task DeleteAndRestore_AreAudited_WithTheApiKeyAsActor_AndFireWebhooks()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await CreateTaskAsync(factory, seed);
        var webhooks = WebhookServiceTests.Service(factory);
        await webhooks.CreateAsync(seed.WorkspaceId, "ERP", "https://erp.acme.com.br/a", WebhookEvents.TaskDeleted | WebhookEvents.TaskRestored, null, ct);
        var trash = new TrashService(factory, new AuditLogService(factory), new WorkItemEventPublisher(webhooks));
        var keyId = Guid.NewGuid();

        await trash.DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", "Integração \"ERP\"", keyId), ct);
        await trash.RestoreAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", "Integração \"ERP\"", keyId), ct);

        await using var db = factory.CreateDbContext();
        var entries = await db.AuditLogEntries.AsNoTracking()
            .Where(a => a.Action == AuditAction.WorkItemDeleted || a.Action == AuditAction.WorkItemRestored)
            .ToListAsync(ct);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(keyId, e.ActorApiKeyId));
        Assert.All(entries, e => Assert.Equal("ana", e.ActorUserId));
        var types = await db.WebhookDeliveries.AsNoTracking().Select(d => d.EventType).OrderBy(t => t).ToListAsync(ct);
        Assert.Equal(["task.deleted", "task.restored"], types);
    }

    [Fact]
    public async Task Purge_RemovesOnlyWhatIsPastTheRetention_AndDetachesEpicChildren()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var epic = await CreateTaskAsync(factory, seed, "Épico");
        var child = await CreateTaskAsync(factory, seed, "Filha");
        var recent = await CreateTaskAsync(factory, seed, "Recente");
        await using (var db = factory.CreateDbContext())
        {
            var tracked = await db.WorkItems.Where(w => w.Id == epic.Id || w.Id == child.Id || w.Id == recent.Id).ToListAsync(ct);
            tracked.Single(w => w.Id == child.Id).ParentEpicId = epic.Id;
            tracked.Single(w => w.Id == epic.Id).DeletedAtUtc = DateTime.UtcNow.AddDays(-31);
            tracked.Single(w => w.Id == recent.Id).DeletedAtUtc = DateTime.UtcNow.AddDays(-29);
            await db.SaveChangesAsync(ct);
        }

        var purged = await new TrashService(factory).PurgeExpiredAsync(30, storage: null, ct);

        Assert.Equal(1, purged);
        await using var check = factory.CreateDbContext();
        var left = await check.WorkItems.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        Assert.DoesNotContain(left, w => w.Id == epic.Id);
        Assert.Null(left.Single(w => w.Id == child.Id).ParentEpicId);
        Assert.NotNull(left.Single(w => w.Id == recent.Id).DeletedAtUtc);
    }

    [Fact]
    public async Task CommentsOfATrashedTask_CannotBeListedOrWritten()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await CreateTaskAsync(factory, seed);
        var comments = new CommentService(factory);
        var comment = await comments.CreateAsync(seed.WorkspaceId, "TASK-1", "Cliente ligou", "ana", null, ct);
        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, "TASK-1", new TrashActor("ana", ""), ct);

        Assert.Null(await comments.ListAsync(seed.WorkspaceId, "TASK-1", ct: ct));
        Assert.Equal(CommentOutcomeStatus.TaskNotFound, (await comments.CreateAsync(seed.WorkspaceId, "TASK-1", "x", "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.NotFound, (await comments.UpdateAsync(seed.WorkspaceId, comment.Comment!.Id, "x", "ana", null, ct)).Status);
    }

    [Fact]
    public async Task Mcp_DeleteTask_NeedsConfirmAndWriteKey_ThenListAndRestore()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await CreateTaskAsync(factory, seed);
        var tools = Tools(factory);
        var keyId = Guid.NewGuid();
        var writer = Principal(seed.WorkspaceId, keyId);
        var reader = Principal(seed.WorkspaceId, keyId, ApiKeyScope.ReadOnly);

        Assert.Contains("só de leitura", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteTask(reader, "TASK-1", confirm: true, ct))).Message);
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteTask(writer, "TASK-1", ct: ct))).Message);
        Assert.NotNull(await tools.GetTask(writer, "TASK-1", ct));

        Assert.Contains("TASK-1", await tools.DeleteTask(writer, "TASK-1", confirm: true, ct));
        await Assert.ThrowsAsync<McpException>(() => tools.GetTask(writer, "TASK-1", ct));
        var inTrash = Assert.Single(await tools.ListTrash(reader, ct));
        Assert.Equal("Assistente via \"ERP\"", inTrash.DeletedBy);
        Assert.Equal(inTrash.DeletedAtUtc.AddDays(30), inTrash.PurgeAfterUtc);
        await Assert.ThrowsAsync<McpException>(() => tools.RestoreTask(reader, "TASK-1", ct));

        Assert.Equal("TASK-1", (await tools.RestoreTask(writer, "TASK-1", ct)).Code);
        await using var db = factory.CreateDbContext();
        Assert.Equal(keyId, (await db.AuditLogEntries.FirstAsync(a => a.Action == AuditAction.WorkItemDeleted, ct)).ActorApiKeyId);
    }
}
