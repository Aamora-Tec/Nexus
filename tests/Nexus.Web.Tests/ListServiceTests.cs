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

public class ListServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid SpaceId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.AddRange(
            new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" },
            new ApplicationUser { Id = "bia", UserName = "bia", Email = "bia@acme.com.br", DisplayName = "Bia" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.AddRange(
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Owner, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "bia", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow });
        db.Spaces.Add(new Space { Id = seed.SpaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações" });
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
        new(factory, Tasks(factory), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory), new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static WorkItemService Tasks(IDbContextFactory<AppDbContext> factory) => new(factory, new WorkItemQueryService(factory));

    private static async Task<WorkItem> CreateTaskAsync(IDbContextFactory<AppDbContext> factory, Seed seed, Guid listId, Guid? statusId = null) =>
        (await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(listId, "Pedido", StatusId: statusId),
            new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken)).Item!;

    [Fact]
    public async Task CreateList_WithoutStatuses_GetsTheUsualThreeColumns()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        var created = await new ListService(factory).CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Pedidos", null, ct);

        var statuses = created.Value!.Statuses.OrderBy(s => s.SortOrder).ToList();
        Assert.Equal(["A Fazer", "Em Andamento", "Concluído"], statuses.Select(s => s.Name));
        Assert.Equal([StatusCategory.ToDo, StatusCategory.InProgress, StatusCategory.Done], statuses.Select(s => s.Category));
        Assert.True(statuses[0].IsDefault);
        Assert.Single(statuses, s => s.IsDefault);
    }

    [Fact]
    public async Task CreateList_WithCustomColumns_ValidatesThemAndTheSpace()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);

        var created = await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Suporte",
            [new StatusInput("Triagem"), new StatusInput("Atendendo", StatusCategory.InProgress, "#3B82F6", IsDefault: true), new StatusInput("Resolvido", StatusCategory.Done)], ct);
        Assert.Equal("Atendendo", created.Value!.Statuses.Single(s => s.IsDefault).Name);

        var invalid = await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "",
            [new StatusInput("A", IsDefault: true), new StatusInput(" ", Color: "azul", IsDefault: true)], ct);
        Assert.Equal(StructureOutcomeStatus.Invalid, invalid.Status);
        Assert.Contains("name", invalid.Errors!.Keys);
        Assert.Contains("statuses", invalid.Errors.Keys);
        Assert.Contains("statuses[1].name", invalid.Errors.Keys);
        Assert.Contains("statuses[1].color", invalid.Errors.Keys);

        var foreignSpace = await lists.CreateListAsync(seed.OtherWorkspaceId, seed.SpaceId, "X", null, ct);
        Assert.Contains("spaceId", foreignSpace.Errors!.Keys);
    }

    [Fact]
    public async Task StatusWithActiveTasks_CannotBeDeletedNorChangeCategory()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);
        var list = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Pedidos", null, ct)).Value!;
        var doing = list.Statuses.Single(s => s.Name == "Em Andamento");
        await CreateTaskAsync(factory, seed, list.Id, doing.Id);

        Assert.Equal(StructureOutcomeStatus.HasActiveTasks, (await lists.DeleteStatusAsync(seed.WorkspaceId, doing.Id, ct)).Status);
        var demote = await lists.UpdateStatusAsync(seed.WorkspaceId, doing.Id, new StatusInput(null, StatusCategory.ToDo), ct);
        Assert.Equal(StructureOutcomeStatus.HasActiveTasks, demote.Status);
        Assert.Equal(1, demote.ActiveTasks);

        // Renomear e recolorir continuam livres.
        var renamed = await lists.UpdateStatusAsync(seed.WorkspaceId, doing.Id, new StatusInput("Fazendo", Color: "#F59E0B"), ct);
        Assert.Equal("Fazendo", renamed.Value!.Name);
    }

    [Fact]
    public async Task DefaultColumn_AlwaysExists_AndMovesWhenAnotherIsMarked()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);
        var list = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Pedidos", null, ct)).Value!;
        var todo = list.Statuses.Single(s => s.IsDefault);
        var done = list.Statuses.Single(s => s.Category == StatusCategory.Done);

        Assert.Equal(StructureOutcomeStatus.Invalid, (await lists.DeleteStatusAsync(seed.WorkspaceId, todo.Id, ct)).Status);
        Assert.Contains("isDefault", (await lists.UpdateStatusAsync(seed.WorkspaceId, todo.Id, new StatusInput(null, IsDefault: false), ct)).Errors!.Keys);

        await lists.UpdateStatusAsync(seed.WorkspaceId, done.Id, new StatusInput(null, IsDefault: true), ct);
        await using var db = factory.CreateDbContext();
        var defaults = await db.TaskStatusDefinitions.Where(s => s.TaskListId == list.Id && s.IsDefault).Select(s => s.Id).ToListAsync(ct);
        Assert.Equal([done.Id], defaults);
    }

    [Fact]
    public async Task DeletingAColumn_MovesTrashedTasksToTheDefault_AndDropsItsTransitions()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);
        var list = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Pedidos", null, ct)).Value!;
        var todo = list.Statuses.Single(s => s.IsDefault);
        var doing = list.Statuses.Single(s => s.Name == "Em Andamento");
        var task = await CreateTaskAsync(factory, seed, list.Id, doing.Id);
        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, task.Id.ToString(), new TrashActor("ana", "Ana"), ct);
        await lists.SetTransitionsAsync(seed.WorkspaceId, list.Id, [new TransitionInput(todo.Id, doing.Id), new TransitionInput(doing.Id, todo.Id)], ct);

        Assert.Equal(StructureOutcomeStatus.Ok, (await lists.DeleteStatusAsync(seed.WorkspaceId, doing.Id, ct)).Status);

        await using var db = factory.CreateDbContext();
        Assert.Equal(todo.Id, (await db.WorkItems.IgnoreQueryFilters().SingleAsync(ct)).StatusId);
        Assert.Empty((await lists.ListTransitionsAsync(seed.WorkspaceId, list.Id, ct))!);
    }

    [Fact]
    public async Task SetTransitions_ReplacesTheRules_AndOnlyAcceptsStatusesOfTheList()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);
        var a = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "A", null, ct)).Value!;
        var b = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "B", null, ct)).Value!;
        var (todo, doing, done) = (a.Statuses.ElementAt(0).Id, a.Statuses.ElementAt(1).Id, a.Statuses.ElementAt(2).Id);

        var set = await lists.SetTransitionsAsync(seed.WorkspaceId, a.Id, [new TransitionInput(todo, doing), new TransitionInput(doing, done), new TransitionInput(todo, doing)], ct);
        Assert.Equal(2, set.Value!.Count);
        var replaced = await lists.SetTransitionsAsync(seed.WorkspaceId, a.Id, [new TransitionInput(todo, done)], ct);
        Assert.Single(replaced.Value!);

        var mixed = await lists.SetTransitionsAsync(seed.WorkspaceId, a.Id, [new TransitionInput(todo, b.Statuses.First().Id), new TransitionInput(todo, todo)], ct);
        Assert.Equal(StructureOutcomeStatus.Invalid, mixed.Status);
        Assert.Equal(2, mixed.Errors!.Count);
        var cleared = await lists.SetTransitionsAsync(seed.WorkspaceId, a.Id, [], ct);
        Assert.Equal(StructureOutcomeStatus.Ok, cleared.Status);
        Assert.Empty(cleared.Value!);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await lists.SetTransitionsAsync(seed.OtherWorkspaceId, a.Id, [], ct)).Status);
    }

    [Fact]
    public async Task DeleteList_OnlyWhenThereAreNoActiveTasks()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var lists = new ListService(factory);
        var list = (await lists.CreateListAsync(seed.WorkspaceId, seed.SpaceId, "Pedidos", null, ct)).Value!;
        var task = await CreateTaskAsync(factory, seed, list.Id);

        Assert.Equal(StructureOutcomeStatus.HasActiveTasks, (await lists.DeleteListAsync(seed.WorkspaceId, list.Id, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await lists.DeleteListAsync(seed.OtherWorkspaceId, list.Id, ct)).Status);
        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, task.Id.ToString(), new TrashActor("ana", "Ana"), ct);

        var deleted = await lists.DeleteListAsync(seed.WorkspaceId, list.Id, ct);

        Assert.Equal(StructureOutcomeStatus.Ok, deleted.Status);
        Assert.Equal(1, deleted.PurgedFromTrash);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.TaskLists.AnyAsync(ct));
    }

    [Fact]
    public async Task Mcp_ListsAndTransitionsAreForAdmins_ColumnsForAnyWriteKey()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);

        await Assert.ThrowsAsync<McpException>(() => tools.CreateList(member, seed.SpaceId, "Pedidos", ct: ct));
        var list = await tools.CreateList(admin, seed.SpaceId, "Pedidos", ct: ct);
        Assert.Equal(3, list.Statuses.Count);

        var column = await tools.CreateStatus(member, list.Id, "Bloqueado", StatusCategory.InProgress, "#EF4444", ct: ct);
        Assert.Equal(3, column.SortOrder);
        await Assert.ThrowsAsync<McpException>(() => tools.CreateStatus(reader, list.Id, "X", ct: ct));
        Assert.Equal("Travado", (await tools.UpdateStatus(member, column.Id, name: "Travado", ct: ct)).Name);

        var todo = list.Statuses[0].Id;
        await Assert.ThrowsAsync<McpException>(() => tools.SetTransitions(member, list.Id, [new TransitionInput(todo, column.Id)], ct));
        Assert.Single(await tools.SetTransitions(admin, list.Id, [new TransitionInput(todo, column.Id)], ct));
        Assert.Equal("Travado", Assert.Single(await tools.ListTransitions(reader, list.Id, ct)).ToStatusName);

        Assert.Contains("excluída", await tools.DeleteStatus(member, column.Id, ct));
        Assert.Empty(await tools.ListTransitions(reader, list.Id, ct));
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteList(admin, list.Id, ct: ct))).Message);
        Assert.Contains("excluída", await tools.DeleteList(admin, list.Id, confirm: true, ct));
    }
}
