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

public class SprintServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid ListId, Guid OtherListId, Guid TodoId, Guid DoneId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.Add(new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow });
        var spaceId = Guid.NewGuid();
        db.Spaces.Add(new Space { Id = spaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações" });
        db.TaskLists.AddRange(
            new TaskList { Id = seed.ListId, SpaceId = spaceId, Name = "Pedidos" },
            new TaskList { Id = seed.OtherListId, SpaceId = spaceId, Name = "Outra" });
        db.TaskStatusDefinitions.AddRange(
            new TaskStatusDefinition { Id = seed.TodoId, TaskListId = seed.ListId, Name = "A fazer", SortOrder = 0, Category = StatusCategory.ToDo, IsDefault = true },
            new TaskStatusDefinition { Id = seed.DoneId, TaskListId = seed.ListId, Name = "Feito", SortOrder = 1, Category = StatusCategory.Done },
            new TaskStatusDefinition { Id = Guid.NewGuid(), TaskListId = seed.OtherListId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
        await db.SaveChangesAsync();
        return seed;
    }

    private static SprintService Sprints(IDbContextFactory<AppDbContext> factory) => new(factory, new WorkItemQueryService(factory));

    private static WorkItemService Tasks(IDbContextFactory<AppDbContext> factory) => new(factory, new WorkItemQueryService(factory));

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
        new(factory, Tasks(factory), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), Sprints(factory), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static readonly DateOnly Monday = new(2026, 12, 14);

    private static async Task<WorkItem> CreateTaskAsync(IDbContextFactory<AppDbContext> factory, Seed seed, string title, Guid? statusId = null) =>
        (await Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, title, StatusId: statusId),
            new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken)).Item!;

    [Fact]
    public async Task Create_ValidatesNameAndDates_AndEditKeepsWhatWasNotSent()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var sprints = Sprints(factory);

        var created = await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput(" Sprint 1 ", "Entregar o módulo de pedidos", Monday, Monday.AddDays(14)), ct);
        Assert.Equal(SprintStatus.Planned, created.Value!.Status);
        Assert.Equal("Sprint 1", created.Value.Name);

        var invalid = await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("", null, Monday, Monday), ct);
        Assert.Equal(["endDate", "name"], invalid.Errors!.Keys.Order());
        Assert.Contains("startDate", (await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("X", null, null, Monday), ct)).Errors!.Keys);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await sprints.CreateAsync(seed.OtherWorkspaceId, seed.ListId, new SprintInput("X", null, Monday, Monday.AddDays(1)), ct)).Status);

        var edited = await sprints.UpdateAsync(seed.WorkspaceId, created.Value.Id, new SprintInput(null, "", null, Monday.AddDays(21)), ct);
        Assert.Equal("Sprint 1", edited.Value!.Name);
        Assert.Null(edited.Value.Goal);
        Assert.Equal(Monday.AddDays(21), DateOnly.FromDateTime(edited.Value.EndDateUtc));
        Assert.Contains("endDate", (await sprints.UpdateAsync(seed.WorkspaceId, created.Value.Id, new SprintInput(null, null, null, Monday.AddDays(-1)), ct)).Errors!.Keys);
    }

    [Fact]
    public async Task OnlyOneActivePerList_AndCompleteSendsUnfinishedToTheBacklog()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var sprints = Sprints(factory);
        var first = (await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("S1", null, Monday, Monday.AddDays(14)), ct)).Value!;
        var second = (await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("S2", null, Monday.AddDays(14), Monday.AddDays(28)), ct)).Value!;
        await CreateTaskAsync(factory, seed, "Aberta");
        await CreateTaskAsync(factory, seed, "Pronta", seed.DoneId);
        await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", first.Id, ct);
        await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-2", first.Id, ct);

        Assert.Equal(SprintStatus.Active, (await sprints.StartAsync(seed.WorkspaceId, first.Id, ct)).Value!.Status);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await sprints.StartAsync(seed.WorkspaceId, second.Id, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await sprints.CompleteAsync(seed.WorkspaceId, second.Id, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await sprints.DeleteAsync(seed.WorkspaceId, first.Id, ct)).Status);

        var completed = await sprints.CompleteAsync(seed.WorkspaceId, first.Id, ct);

        Assert.Equal(SprintStatus.Completed, completed.Value!.Status);
        Assert.NotNull(completed.Value.CompletedAtUtc);
        await using var db = factory.CreateDbContext();
        var tasks = await db.WorkItems.AsNoTracking().OrderBy(w => w.Number).ToListAsync(ct);
        Assert.Null(tasks[0].SprintId);
        Assert.Equal(first.Id, tasks[1].SprintId);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await sprints.UpdateAsync(seed.WorkspaceId, first.Id, new SprintInput("X", null, null, null), ct)).Status);
        Assert.Contains("sprintId", (await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", first.Id, ct)).Errors!.Keys);
    }

    [Fact]
    public async Task SetTaskSprint_OnlyWithSprintsOfTheTasksList_AndNullGoesBackToBacklog()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var sprints = Sprints(factory);
        var mine = (await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("S1", null, Monday, Monday.AddDays(14)), ct)).Value!;
        var foreign = (await sprints.CreateAsync(seed.WorkspaceId, seed.OtherListId, new SprintInput("Outra", null, Monday, Monday.AddDays(14)), ct)).Value!;
        await CreateTaskAsync(factory, seed, "Pedido");

        Assert.Equal(mine.Id, (await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", mine.Id, ct)).Value!.SprintId);
        Assert.Contains("sprintId", (await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", foreign.Id, ct)).Errors!.Keys);
        Assert.Null((await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", null, ct)).Value!.SprintId);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await sprints.SetTaskSprintAsync(seed.OtherWorkspaceId, "TASK-1", null, ct)).Status);
    }

    [Fact]
    public async Task Delete_SendsTasksBackToTheBacklog_IncludingTrashedOnes()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var sprints = Sprints(factory);
        var sprint = (await sprints.CreateAsync(seed.WorkspaceId, seed.ListId, new SprintInput("S1", null, Monday, Monday.AddDays(14)), ct)).Value!;
        await CreateTaskAsync(factory, seed, "Ativa");
        await CreateTaskAsync(factory, seed, "Na lixeira");
        await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-1", sprint.Id, ct);
        await sprints.SetTaskSprintAsync(seed.WorkspaceId, "TASK-2", sprint.Id, ct);
        await new TrashService(factory).DeleteAsync(seed.WorkspaceId, "TASK-2", new TrashActor("ana", "Ana"), ct);

        Assert.Equal(StructureOutcomeStatus.NotFound, (await sprints.DeleteAsync(seed.OtherWorkspaceId, sprint.Id, ct)).Status);
        var deleted = await sprints.DeleteAsync(seed.WorkspaceId, sprint.Id, ct);

        Assert.Equal(1, deleted.ActiveTasks);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.Sprints.AnyAsync(ct));
        Assert.All(await db.WorkItems.IgnoreQueryFilters().ToListAsync(ct), w => Assert.Null(w.SprintId));
    }

    [Fact]
    public async Task Mcp_SprintTools_NeedAWriteKey_AndConfirmToDelete()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var writer = Principal(seed.WorkspaceId);
        var reader = Principal(seed.WorkspaceId, ApiKeyScope.ReadOnly);
        await CreateTaskAsync(factory, seed, "Pedido");

        await Assert.ThrowsAsync<McpException>(() => tools.CreateSprint(reader, seed.ListId, "S1", Monday, Monday.AddDays(14), ct: ct));
        var sprint = await tools.CreateSprint(writer, seed.ListId, "S1", Monday, Monday.AddDays(14), ct: ct);
        Assert.Equal(sprint.Id, (await tools.SetTaskSprint(writer, "TASK-1", sprint.Id, ct)).SprintId);
        Assert.Equal(SprintStatus.Active, (await tools.StartSprint(writer, sprint.Id, ct)).Status);
        Assert.Single(await tools.ListSprints(reader, seed.ListId, ct: ct));
        Assert.Equal(SprintStatus.Completed, (await tools.CompleteSprint(writer, sprint.Id, ct)).Status);
        Assert.Empty(await tools.ListSprints(reader, seed.ListId, ct: ct));
        Assert.Single(await tools.ListSprints(reader, seed.ListId, includeCompleted: true, ct));

        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteSprint(writer, sprint.Id, ct: ct))).Message);
        Assert.Contains("excluída", await tools.DeleteSprint(writer, sprint.Id, confirm: true, ct));
    }
}
