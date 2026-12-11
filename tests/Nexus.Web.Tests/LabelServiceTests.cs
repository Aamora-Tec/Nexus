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

public class LabelServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid ListId, Guid OtherListId);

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
        var spaceId = Guid.NewGuid();
        db.Spaces.Add(new Space { Id = spaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações" });
        foreach (var listId in new[] { seed.ListId, seed.OtherListId })
        {
            db.TaskLists.Add(new TaskList { Id = listId, SpaceId = spaceId, Name = "Lista" });
            db.TaskStatusDefinitions.Add(new TaskStatusDefinition { Id = Guid.NewGuid(), TaskListId = listId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
        }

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

    private static WorkItemService Tasks(IDbContextFactory<AppDbContext> factory) => new(factory, new WorkItemQueryService(factory));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory) =>
        new(factory, Tasks(factory), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    [Fact]
    public async Task Create_Update_Delete_ValidatingFields()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var labels = new LabelService(factory);

        var bug = await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput(" Bug ", "#EB5A46", "Defeito em produção"), ct);
        var urgent = await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("Urgente", "#F2D600"), ct);
        Assert.Equal("Bug", bug.Value!.Name);
        Assert.Equal(1, urgent.Value!.SortOrder);

        var invalid = await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("", "vermelho", new string('a', 201)), ct);
        Assert.Equal(["color", "description", "name"], invalid.Errors!.Keys.Order());

        var edited = await labels.UpdateAsync(seed.WorkspaceId, bug.Value.Id, new LabelInput("Defeito", null, Description: ""), ct);
        Assert.Equal("Defeito", edited.Value!.Name);
        Assert.Equal("#EB5A46", edited.Value.Color);
        Assert.Null(edited.Value.Description);

        Assert.Equal(StructureOutcomeStatus.Ok, (await labels.DeleteAsync(seed.WorkspaceId, urgent.Value.Id, ct)).Status);
        Assert.Equal(["Defeito"], (await labels.ListAsync(seed.WorkspaceId, seed.ListId, ct))!.Select(l => l.Name));
    }

    [Fact]
    public async Task AnotherWorkspace_SeesNothing()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var labels = new LabelService(factory);
        var bug = (await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("Bug", "#EB5A46"), ct)).Value!;
        await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido"), new WorkItemActor("ana", "Ana"), ct);

        Assert.Null(await labels.ListAsync(seed.OtherWorkspaceId, seed.ListId, ct));
        Assert.Equal(StructureOutcomeStatus.NotFound, (await labels.CreateAsync(seed.OtherWorkspaceId, seed.ListId, new LabelInput("X", "#000000"), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await labels.UpdateAsync(seed.OtherWorkspaceId, bug.Id, new LabelInput("X", null), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await labels.DeleteAsync(seed.OtherWorkspaceId, bug.Id, ct)).Status);
        Assert.Null(await labels.GetTaskLabelsAsync(seed.OtherWorkspaceId, "TASK-1", ct));
        Assert.Equal(StructureOutcomeStatus.NotFound, (await labels.SetTaskLabelsAsync(seed.OtherWorkspaceId, "TASK-1", [bug.Id], ct)).Status);
    }

    [Fact]
    public async Task SetTaskLabels_ReplacesTheSet_OnlyWithLabelsOfTheTasksList_AndTouchesUpdatedAt()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var labels = new LabelService(factory);
        var bug = (await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("Bug", "#EB5A46"), ct)).Value!;
        var urgent = (await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("Urgente", "#F2D600"), ct)).Value!;
        var foreign = (await labels.CreateAsync(seed.WorkspaceId, seed.OtherListId, new LabelInput("De outra lista", "#000000"), ct)).Value!;
        await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido"), new WorkItemActor("ana", "Ana"), ct);

        var set = await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-1", [bug.Id, urgent.Id, bug.Id], ct);
        Assert.Equal(["Bug", "Urgente"], set.Value!.Select(l => l.Name));
        Assert.NotNull((await Tasks(factory).GetAsync(seed.WorkspaceId, "TASK-1", ct))!.UpdatedAtUtc);

        Assert.Equal(["Urgente"], (await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-1", [urgent.Id], ct)).Value!.Select(l => l.Name));
        var wrongList = await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-1", [foreign.Id], ct);
        Assert.Contains("labelIds", wrongList.Errors!.Keys);
        Assert.Empty((await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-1", [], ct)).Value!);
    }

    [Fact]
    public async Task DeletingALabel_TakesItOffEveryTask()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var labels = new LabelService(factory);
        var bug = (await labels.CreateAsync(seed.WorkspaceId, seed.ListId, new LabelInput("Bug", "#EB5A46"), ct)).Value!;
        await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido 1"), new WorkItemActor("ana", "Ana"), ct);
        await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido 2"), new WorkItemActor("ana", "Ana"), ct);
        await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-1", [bug.Id], ct);
        await labels.SetTaskLabelsAsync(seed.WorkspaceId, "TASK-2", [bug.Id], ct);
        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, "TASK-2", new TrashActor("ana", "Ana"), ct);

        var deleted = await labels.DeleteAsync(seed.WorkspaceId, bug.Id, ct);

        Assert.Equal(2, deleted.ActiveTasks);
        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.WorkItemLabels.IgnoreQueryFilters().CountAsync(ct));
    }

    [Fact]
    public async Task Mcp_ManagingLabelsIsForAdmins_ApplyingIsForAnyWriteKey()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);
        await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido"), new WorkItemActor("ana", "Ana"), ct);

        await Assert.ThrowsAsync<McpException>(() => tools.CreateLabel(member, seed.ListId, "Bug", "#EB5A46", ct: ct));
        var bug = await tools.CreateLabel(admin, seed.ListId, "Bug", "#EB5A46", ct: ct);
        Assert.Equal("Defeito", (await tools.UpdateLabel(admin, bug.Id, name: "Defeito", ct: ct)).Name);
        Assert.Single(await tools.ListLabels(reader, seed.ListId, ct));

        await Assert.ThrowsAsync<McpException>(() => tools.SetTaskLabels(reader, "TASK-1", [bug.Id], ct));
        Assert.Single(await tools.SetTaskLabels(member, "TASK-1", [bug.Id], ct));
        Assert.Equal("Defeito", Assert.Single(await tools.GetTaskLabels(reader, "TASK-1", ct)).Name);

        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteLabel(admin, bug.Id, ct: ct))).Message);
        Assert.Contains("1 tarefa(s)", await tools.DeleteLabel(admin, bug.Id, confirm: true, ct));
        Assert.Empty(await tools.GetTaskLabels(reader, "TASK-1", ct));
    }
}
