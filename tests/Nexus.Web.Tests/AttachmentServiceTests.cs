using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Api;
using Nexus.Web.Mcp;
using Nexus.Web.Services;

namespace Nexus.Web.Tests;

public class AttachmentServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId, Guid ListId);

    // Cabeçalho mínimo de um PNG: a verificação de assinatura só olha os primeiros bytes.
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory, WorkspacePlan plan = WorkspacePlan.Pro)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.AddRange(
            new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", DisplayName = "Ana" },
            new ApplicationUser { Id = "bia", UserName = "bia", Email = "bia@acme.com.br", DisplayName = "Bia" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceSubscriptions.Add(new WorkspaceSubscription { WorkspaceId = seed.WorkspaceId, Plan = plan, Status = SubscriptionStatus.Active, CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.AddRange(
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Admin, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "bia", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow });
        var spaceId = Guid.NewGuid();
        db.Spaces.Add(new Space { Id = spaceId, WorkspaceId = seed.WorkspaceId, Name = "Operações" });
        db.TaskLists.Add(new TaskList { Id = seed.ListId, SpaceId = spaceId, Name = "Pedidos" });
        db.TaskStatusDefinitions.Add(new TaskStatusDefinition { Id = Guid.NewGuid(), TaskListId = seed.ListId, Name = "A fazer", Category = StatusCategory.ToDo, IsDefault = true });
        await db.SaveChangesAsync();
        await new WorkItemService(factory, new WorkItemQueryService(factory))
            .CreateAsync(seed.WorkspaceId, new CreateWorkItemRequest(seed.ListId, "Pedido"), new WorkItemActor("ana", "Ana"), TestContext.Current.CancellationToken);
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

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory, AttachmentService attachments) =>
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory),
            new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), attachments, TestMembers.Service(factory), TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static Task<StructureOutcome<WorkItemAttachment>> UploadAsync(AttachmentService service, Guid workspaceId, byte[] bytes, string name = "foto.png", string type = "image/png", string user = "ana", long? length = null) =>
        service.UploadAsync(workspaceId, "TASK-1", name, type, length ?? bytes.Length, new MemoryStream(bytes), user, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Upload_List_Open_AndTheFileIsOnDisk()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var service = TestAttachments.Service(factory);

        var uploaded = await UploadAsync(service, seed.WorkspaceId, Png, name: "C:\\fotos\\..\\foto.png");

        Assert.Equal(StructureOutcomeStatus.Ok, uploaded.Status);
        Assert.Equal("foto.png", uploaded.Value!.FileName);
        Assert.Equal("Ana", uploaded.Value.UploadedByUser!.DisplayName);
        Assert.Single((await service.ListAsync(seed.WorkspaceId, "TASK-1", ct))!);
        var opened = await service.OpenAsync(seed.WorkspaceId, uploaded.Value.Id, ct);
        Assert.Equal(Png, await File.ReadAllBytesAsync(opened!.Value.FullPath, ct));
        Assert.Null(await service.OpenAsync(seed.OtherWorkspaceId, uploaded.Value.Id, ct));
        Assert.Null(await service.ListAsync(seed.OtherWorkspaceId, "TASK-1", ct));
    }

    [Fact]
    public async Task Upload_RejectsWrongTypesAndContentThatDoesNotMatch()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var service = TestAttachments.Service(factory);

        Assert.Equal(StructureOutcomeStatus.Invalid, (await UploadAsync(service, seed.WorkspaceId, Png, name: "virus.exe", type: "application/x-msdownload")).Status);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await UploadAsync(service, seed.WorkspaceId, Encoding.UTF8.GetBytes("não sou png"), type: "image/png")).Status);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await UploadAsync(service, seed.WorkspaceId, [], name: "vazio.txt", type: "text/plain")).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await UploadAsync(service, seed.OtherWorkspaceId, Png)).Status);
    }

    [Fact]
    public async Task SizeLimit_FollowsThePlan_AndIsConfigurable()
    {
        var factory = TestDb.CreateFactory();
        var pro = await SeedAsync(factory, WorkspacePlan.Pro);
        var ct = TestContext.Current.CancellationToken;
        var service = TestAttachments.Service(factory, enforceLimits: true, new Dictionary<string, string?> { ["ATTACHMENT_MAX_MB_PRO"] = "2" });

        Assert.Equal(2L * 1024 * 1024, await service.MaxBytesForWorkspaceAsync(pro.WorkspaceId, ct));
        Assert.Equal(100L * 1024 * 1024, service.MaxBytesFor(WorkspacePlan.Business));
        var tooBig = await UploadAsync(service, pro.WorkspaceId, Png, length: 3L * 1024 * 1024);
        Assert.Equal(StructureOutcomeStatus.TooLarge, tooBig.Status);
        Assert.Contains("2 MB", tooBig.ErrorText);

        // Limites de plano desligados (self-hosted): vale o do Business.
        Assert.Equal(100L * 1024 * 1024, await TestAttachments.Service(factory).MaxBytesForWorkspaceAsync(pro.WorkspaceId, ct));
    }

    [Fact]
    public async Task Delete_ByTheUploaderOrAnAdmin_RemovesTheFile()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var service = TestAttachments.Service(factory);
        var byAna = (await UploadAsync(service, seed.WorkspaceId, Png, user: "ana")).Value!;
        var byBia = (await UploadAsync(service, seed.WorkspaceId, Png, user: "bia")).Value!;
        var anaPath = (await service.OpenAsync(seed.WorkspaceId, byAna.Id, ct))!.Value.FullPath;

        Assert.Equal(StructureOutcomeStatus.Forbidden, (await service.DeleteAsync(seed.WorkspaceId, byAna.Id, new AttachmentActor("bia", IsAdmin: false), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Ok, (await service.DeleteAsync(seed.WorkspaceId, byBia.Id, new AttachmentActor("bia", IsAdmin: false), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Ok, (await service.DeleteAsync(seed.WorkspaceId, byAna.Id, new AttachmentActor("bia", IsAdmin: true), ct)).Status);
        Assert.False(File.Exists(anaPath));
        Assert.Empty((await service.ListAsync(seed.WorkspaceId, "TASK-1", ct))!);
    }

    [Fact]
    public async Task Mcp_ListsAndDeletes_WithTheSameRules()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var service = TestAttachments.Service(factory);
        var tools = Tools(factory, service);
        var byAna = (await UploadAsync(service, seed.WorkspaceId, Png, user: "ana")).Value!;

        var listed = Assert.Single(await tools.ListAttachments(Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly), "TASK-1", ct));
        Assert.Equal($"/api/v1/attachments/{byAna.Id}/content", listed.ContentUrl);
        await Assert.ThrowsAsync<McpException>(() => tools.DeleteAttachment(Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly), byAna.Id, confirm: true, ct));
        Assert.Contains("Owner/Admin", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteAttachment(Principal(seed.WorkspaceId, creator: "bia"), byAna.Id, confirm: true, ct))).Message);
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteAttachment(Principal(seed.WorkspaceId), byAna.Id, ct: ct))).Message);
        Assert.Contains("excluído", await tools.DeleteAttachment(Principal(seed.WorkspaceId), byAna.Id, confirm: true, ct));
    }
}
