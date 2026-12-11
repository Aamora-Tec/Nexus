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

public class CustomFieldServiceTests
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
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory), new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static Task CreateTaskAsync(IDbContextFactory<AppDbContext> factory, Seed seed, Guid? listId = null) =>
        Tasks(factory).CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(listId ?? seed.ListId, "Pedido"), new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Create_ValidatesNameTypeAndOptions()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var fields = new CustomFieldService(factory);

        var region = await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Região", CustomFieldType.Select, true, ["Sul", " Sudeste ", "Sul"], ct);
        Assert.Equal(["Sul", "Sudeste"], region.Value!.Options.Select(o => o.Label));
        Assert.True(region.Value.Required);

        Assert.Contains("options", (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Vazio", CustomFieldType.Select, false, [], ct)).Errors!.Keys);
        Assert.Contains("options", (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Valor", CustomFieldType.Number, false, ["x"], ct)).Errors!.Keys);
        Assert.Contains("name", (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, " ", CustomFieldType.Text, false, null, ct)).Errors!.Keys);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await fields.CreateAsync(seed.OtherWorkspaceId, seed.ListId, "X", CustomFieldType.Text, false, null, ct)).Status);
    }

    [Fact]
    public async Task SetTaskValues_NormalizesByType_AndRejectsWhatDoesNotFit()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var fields = new CustomFieldService(factory);
        var amount = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Valor", CustomFieldType.Number, false, null, ct)).Value!;
        var due = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Entrega", CustomFieldType.Date, false, null, ct)).Value!;
        var region = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Região", CustomFieldType.Select, false, ["Sul", "Sudeste"], ct)).Value!;
        var foreign = (await fields.CreateAsync(seed.WorkspaceId, seed.OtherListId, "De outra lista", CustomFieldType.Text, false, null, ct)).Value!;
        await CreateTaskAsync(factory, seed);

        var set = await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1",
            new Dictionary<Guid, string?> { [amount.Id] = " 1250.50 ", [due.Id] = "2026-12-24", [region.Id] = "sudeste" }, ct);

        var byField = set.Value!.ToDictionary(v => v.Field.Id);
        Assert.Equal("1250.50", byField[amount.Id].Value);
        Assert.Equal("2026-12-24", byField[due.Id].Value);
        Assert.Equal(region.Options.Single(o => o.Label == "Sudeste").Id.ToString(), byField[region.Id].Value);
        Assert.Equal("Sudeste", byField[region.Id].OptionLabel);
        Assert.NotNull((await Tasks(factory).GetAsync(seed.WorkspaceId, "TASK-1", ct))!.UpdatedAtUtc);

        var bad = await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1",
            new Dictionary<Guid, string?> { [amount.Id] = "1.250,50", [due.Id] = "24/12/2026", [region.Id] = "Norte", [foreign.Id] = "x" }, ct);
        Assert.Equal(4, bad.Errors!.Count);

        var cleared = await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1", new Dictionary<Guid, string?> { [amount.Id] = null }, ct);
        Assert.Null(cleared.Value!.Single(v => v.Field.Id == amount.Id).Value);
        Assert.Equal("2026-12-24", cleared.Value!.Single(v => v.Field.Id == due.Id).Value);
    }

    [Fact]
    public async Task RequiredField_CannotBeCleared()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var fields = new CustomFieldService(factory);
        var client = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Cliente", CustomFieldType.Text, true, null, ct)).Value!;
        await CreateTaskAsync(factory, seed);
        await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1", new Dictionary<Guid, string?> { [client.Id] = "Josapar" }, ct);

        var cleared = await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1", new Dictionary<Guid, string?> { [client.Id] = "" }, ct);

        Assert.Equal(StructureOutcomeStatus.Invalid, cleared.Status);
        Assert.Equal("Josapar", (await fields.GetTaskValuesAsync(seed.WorkspaceId, "TASK-1", ct))!.Single().Value);
    }

    [Fact]
    public async Task UpdatingOptions_KeepsRenamesAddsAndClearsTasksUsingARemovedOne()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var fields = new CustomFieldService(factory);
        var region = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Região", CustomFieldType.Select, false, ["Sul", "Sudeste"], ct)).Value!;
        var (south, southeast) = (region.Options.Single(o => o.Label == "Sul"), region.Options.Single(o => o.Label == "Sudeste"));
        await CreateTaskAsync(factory, seed);
        await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1", new Dictionary<Guid, string?> { [region.Id] = "Sul" }, ct);

        var updated = await fields.UpdateAsync(seed.WorkspaceId, region.Id, "Regional", null, null,
            [new CustomFieldOptionInput(southeast.Id, "Sudeste e RJ"), new CustomFieldOptionInput(null, "Norte")], ct);

        Assert.Equal("Regional", updated.Value!.Name);
        Assert.Equal(["Sudeste e RJ", "Norte"], updated.Value.Options.Select(o => o.Label));
        Assert.Equal(southeast.Id, updated.Value.Options.First().Id);
        Assert.Null((await fields.GetTaskValuesAsync(seed.WorkspaceId, "TASK-1", ct))!.Single().Value);

        var foreignOption = await fields.UpdateAsync(seed.WorkspaceId, region.Id, null, null, null, [new CustomFieldOptionInput(south.Id, "Sul")], ct);
        Assert.Contains("options", foreignOption.Errors!.Keys);
    }

    [Fact]
    public async Task DeletingAField_RemovesItsValues()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var fields = new CustomFieldService(factory);
        var client = (await fields.CreateAsync(seed.WorkspaceId, seed.ListId, "Cliente", CustomFieldType.Text, false, null, ct)).Value!;
        await CreateTaskAsync(factory, seed);
        await fields.SetTaskValuesAsync(seed.WorkspaceId, "TASK-1", new Dictionary<Guid, string?> { [client.Id] = "Josapar" }, ct);

        Assert.Equal(StructureOutcomeStatus.NotFound, (await fields.DeleteAsync(seed.OtherWorkspaceId, client.Id, ct)).Status);
        var deleted = await fields.DeleteAsync(seed.WorkspaceId, client.Id, ct);

        Assert.Equal(1, deleted.ActiveTasks);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.CustomFieldValues.IgnoreQueryFilters().AnyAsync(ct));
        Assert.Empty((await fields.GetTaskValuesAsync(seed.WorkspaceId, "TASK-1", ct))!);
    }

    [Fact]
    public async Task Mcp_ManagingFieldsIsForAdmins_FillingIsForAnyWriteKey()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);
        await CreateTaskAsync(factory, seed);

        await Assert.ThrowsAsync<McpException>(() => tools.CreateCustomField(member, seed.ListId, "Valor", CustomFieldType.Number, ct: ct));
        var amount = await tools.CreateCustomField(admin, seed.ListId, "Valor", CustomFieldType.Number, ct: ct);
        Assert.Single(await tools.ListCustomFields(reader, seed.ListId, ct));

        await Assert.ThrowsAsync<McpException>(() => tools.SetTaskCustomFields(reader, "TASK-1", new Dictionary<Guid, string?> { [amount.Id] = "10" }, ct));
        Assert.Equal("10", Assert.Single(await tools.SetTaskCustomFields(member, "TASK-1", new Dictionary<Guid, string?> { [amount.Id] = "10" }, ct)).Value);
        Assert.Contains(amount.Id.ToString(), (await Assert.ThrowsAsync<McpException>(() =>
            tools.SetTaskCustomFields(member, "TASK-1", new Dictionary<Guid, string?> { [amount.Id] = "dez" }, ct))).Message);

        Assert.Equal("Valor (R$)", (await tools.UpdateCustomField(admin, amount.Id, name: "Valor (R$)", ct: ct)).Name);
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteCustomField(admin, amount.Id, ct: ct))).Message);
        Assert.Contains("1 valor(es)", await tools.DeleteCustomField(admin, amount.Id, confirm: true, ct));
    }
}
