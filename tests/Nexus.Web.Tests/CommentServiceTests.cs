using System.Security.Claims;
using System.Text.Json;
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

public class CommentServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid TaskId, Guid OtherTaskId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.AddRange(
            new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" },
            new ApplicationUser { Id = "bia", UserName = "bia", Email = "bia@acme.com.br", DisplayName = "Bia" });
        foreach (var (workspaceId, taskId) in new[] { (seed.WorkspaceId, seed.TaskId), (seed.OtherWorkspaceId, seed.OtherTaskId) })
        {
            var spaceId = Guid.NewGuid();
            var listId = Guid.NewGuid();
            var statusId = Guid.NewGuid();
            db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "W", Slug = workspaceId.ToString("N"), CreatedAtUtc = DateTime.UtcNow });
            db.Spaces.Add(new Space { Id = spaceId, WorkspaceId = workspaceId, Name = "Operações" });
            db.TaskLists.Add(new TaskList { Id = listId, SpaceId = spaceId, Name = "Pedidos" });
            db.TaskStatusDefinitions.Add(new TaskStatusDefinition { Id = statusId, TaskListId = listId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
            db.WorkItems.Add(new WorkItem { Id = taskId, TaskListId = listId, StatusId = statusId, Number = 1, Title = "Pedido 1001", CreatedAtUtc = DateTime.UtcNow });
        }

        await db.SaveChangesAsync();
        return seed;
    }

    private static (CommentService Comments, WebhookService Webhooks) Services(IDbContextFactory<AppDbContext> factory)
    {
        var webhooks = WebhookServiceTests.Service(factory);
        return (new CommentService(factory, new WorkItemEventPublisher(webhooks)), webhooks);
    }

    private static ClaimsPrincipal Principal(Guid workspaceId, ApiKeyScope scope = ApiKeyScope.ReadWrite) =>
        new(new ClaimsIdentity(
        [
            new Claim(ApiKeyClaims.KeyId, Guid.NewGuid().ToString()),
            new Claim(ApiKeyClaims.WorkspaceId, workspaceId.ToString()),
            new Claim(ApiKeyClaims.KeyName, "ERP"),
            new Claim(ApiKeyClaims.CreatedByUserId, "ana"),
            new Claim(ApiKeyClaims.Scope, scope.ToString()),
            new Claim(ApiKeyClaims.ApiAccessAllowed, "true"),
            new Claim(ApiKeyClaims.WorkspaceArchived, "false"),
        ], ApiKeyAuthenticationHandler.SchemeName));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory), new TrashService(factory), new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory),
            new ConfigurationBuilder().Build());

    [Fact]
    public async Task Create_ThenList_ByTaskCode_SignedByTheAuthor()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var (comments, _) = Services(factory);

        var created = await comments.CreateAsync(seed.WorkspaceId, "TASK-1", "  Cliente ligou  ", "ana", null, ct);
        var page = await comments.ListAsync(seed.WorkspaceId, "TASK-1", ct: ct);

        Assert.Equal(CommentOutcomeStatus.Ok, created.Status);
        Assert.Equal("Cliente ligou", created.Comment!.Content);
        Assert.Equal("Ana", created.Comment.User!.DisplayName);
        var only = Assert.Single(page!.Items);
        Assert.Equal(created.Comment.Id, only.Id);
        Assert.Equal(1, page.Total);
    }

    [Fact]
    public async Task TasksAndCommentsOfAnotherWorkspace_AreNotFound()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var (comments, _) = Services(factory);
        var foreign = await comments.CreateAsync(seed.OtherWorkspaceId, seed.OtherTaskId.ToString(), "Outro", "ana", null, ct);

        Assert.Null(await comments.ListAsync(seed.WorkspaceId, seed.OtherTaskId.ToString(), ct: ct));
        Assert.Equal(CommentOutcomeStatus.TaskNotFound, (await comments.CreateAsync(seed.WorkspaceId, seed.OtherTaskId.ToString(), "x", "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.NotFound, (await comments.UpdateAsync(seed.WorkspaceId, foreign.Comment!.Id, "x", "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.NotFound, (await comments.DeleteAsync(seed.WorkspaceId, foreign.Comment.Id, "ana", null, ct)).Status);
    }

    [Fact]
    public async Task Validation_RejectsEmptyAndTooLong()
    {
        var factory = TestDb.CreateFactory();
        await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var (comments, _) = Services(factory);
        var workspaceId = (await factory.CreateDbContext().Workspaces.FirstAsync(ct)).Id;

        Assert.Equal(CommentOutcomeStatus.Invalid, (await comments.CreateAsync(workspaceId, "TASK-1", "   ", "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.Invalid, (await comments.CreateAsync(workspaceId, "TASK-1", new string('a', WorkItemComment.MaxContentLength + 1), "ana", null, ct)).Status);
    }

    [Fact]
    public async Task OnlyTheAuthor_EditsOrDeletes()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var (comments, _) = Services(factory);
        var byBia = await comments.CreateAsync(seed.WorkspaceId, "TASK-1", "Da Bia", "bia", null, ct);

        Assert.Equal(CommentOutcomeStatus.NotAuthor, (await comments.UpdateAsync(seed.WorkspaceId, byBia.Comment!.Id, "x", "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.NotAuthor, (await comments.DeleteAsync(seed.WorkspaceId, byBia.Comment.Id, "ana", null, ct)).Status);
        Assert.Equal(CommentOutcomeStatus.NotAuthor, (await comments.DeleteAsync(seed.WorkspaceId, byBia.Comment.Id, null, null, ct)).Status);

        var edited = await comments.UpdateAsync(seed.WorkspaceId, byBia.Comment.Id, "Da Bia, revisado", "bia", null, ct);
        Assert.Equal("Da Bia, revisado", edited.Comment!.Content);
        Assert.NotNull(edited.Comment.UpdatedAtUtc);
        Assert.Equal(CommentOutcomeStatus.Ok, (await comments.DeleteAsync(seed.WorkspaceId, byBia.Comment.Id, "bia", null, ct)).Status);
        Assert.Equal(0, (await comments.ListAsync(seed.WorkspaceId, "TASK-1", ct: ct))!.Total);
    }

    [Fact]
    public async Task EditAndDelete_EnqueueCommentUpdatedAndDeleted()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var (comments, webhooks) = Services(factory);
        await webhooks.CreateAsync(seed.WorkspaceId, "ERP", "https://erp.acme.com.br/a", WebhookEvents.CommentUpdated | WebhookEvents.CommentDeleted, null, ct);
        var created = await comments.CreateAsync(seed.WorkspaceId, "TASK-1", "Antes", "ana", null, ct);

        await comments.UpdateAsync(seed.WorkspaceId, created.Comment!.Id, "Depois", "ana", new EventActor("ana"), ct);
        await comments.DeleteAsync(seed.WorkspaceId, created.Comment.Id, "ana", new EventActor("ana"), ct);

        await using var db = factory.CreateDbContext();
        var deliveries = await db.WebhookDeliveries.AsNoTracking().OrderBy(d => d.EventType).ToListAsync(ct);
        Assert.Equal(["comment.deleted", "comment.updated"], deliveries.Select(d => d.EventType));
        var updated = JsonDocument.Parse(deliveries[1].Payload).RootElement;
        Assert.Equal("Antes", updated.GetProperty("previous").GetProperty("content").GetString());
        Assert.Equal("Depois", updated.GetProperty("comment").GetProperty("content").GetString());
        var deleted = JsonDocument.Parse(deliveries[0].Payload).RootElement;
        Assert.Equal(created.Comment.Id, deleted.GetProperty("comment").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Mcp_ReadOnlyKey_ListsButDoesNotWrite()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var created = await tools.CreateComment(Principal(seed.WorkspaceId), "TASK-1", "Cliente ligou", ct);
        var reader = Principal(seed.WorkspaceId, ApiKeyScope.ReadOnly);

        Assert.Equal("Ana", created.Author!.Name);
        Assert.Single((await tools.ListComments(reader, "TASK-1", ct: ct)).Items);
        Assert.Contains("só de leitura", (await Assert.ThrowsAsync<McpException>(() => tools.CreateComment(reader, "TASK-1", "x", ct))).Message);
        await Assert.ThrowsAsync<McpException>(() => tools.UpdateComment(reader, created.Id, "x", ct));
        await Assert.ThrowsAsync<McpException>(() => tools.DeleteComment(reader, created.Id, ct));

        Assert.Equal("Editado", (await tools.UpdateComment(Principal(seed.WorkspaceId), created.Id, "Editado", ct)).Content);
        Assert.Equal("Comentário excluído.", await tools.DeleteComment(Principal(seed.WorkspaceId), created.Id, ct));
        Assert.Contains("TASK-9", (await Assert.ThrowsAsync<McpException>(() => tools.ListComments(reader, "TASK-9", ct: ct))).Message);
    }
}
