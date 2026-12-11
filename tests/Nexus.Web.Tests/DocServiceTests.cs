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

public class DocServiceTests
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
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory),
            new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), TestMembers.Service(factory), TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    [Fact]
    public async Task Create_GoesThroughTheSequencer_AndWritesTheReadingHtml()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var docs = TestDocs.Service(factory);

        var created = await docs.CreateAsync(seed.WorkspaceId, " Ata da reunião ", "Pauta\n\nItem <1> & 2", "ana", ct);

        var doc = created.Value!;
        Assert.Equal("Ata da reunião", doc.Title);
        Assert.Equal(DocPageType.Text, doc.Type);
        Assert.Equal(1, doc.Revision);
        Assert.Equal("Pauta\n\nItem <1> & 2", DocService.PlainText(doc));
        Assert.Equal("<p>Pauta</p><p><br></p><p>Item &lt;1&gt; &amp; 2</p>", doc.ContentHtml);
        Assert.Equal(1, doc.HtmlRevision);
        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.DocOperations.CountAsync(ct));
    }

    [Fact]
    public async Task Update_ReplacesTheWholeText_AsANewRevision_AndRenames()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var docs = TestDocs.Service(factory);
        var doc = (await docs.CreateAsync(seed.WorkspaceId, "Ata", "Primeira versão", "ana", ct)).Value!;

        var updated = await docs.UpdateAsync(seed.WorkspaceId, doc.Id, "Ata final", "Segunda versão\ncom duas linhas", "bia", ct);

        Assert.Equal("Ata final", updated.Value!.Title);
        Assert.Equal(2, updated.Value.Revision);
        Assert.Equal("Segunda versão\ncom duas linhas", DocService.PlainText(updated.Value));
        Assert.Equal("bia", updated.Value.UpdatedByUserId);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await docs.UpdateAsync(seed.OtherWorkspaceId, doc.Id, "x", null, "ana", ct)).Status);
        Assert.Contains("title", (await docs.UpdateAsync(seed.WorkspaceId, doc.Id, " ", null, "ana", ct)).Errors!.Keys);
    }

    [Fact]
    public async Task OldHtmlOnlyPage_IsSeededWithTheNewText()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        await using (var db = factory.CreateDbContext())
        {
            db.DocPages.Add(new DocPage { Id = id, WorkspaceId = seed.WorkspaceId, Title = "Antiga", Type = DocPageType.Text, ContentHtml = "<p>Texto <b>antigo</b></p>", CreatedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(ct);
        }

        var docs = TestDocs.Service(factory);
        Assert.Equal("Texto antigo", DocService.PlainText((await docs.GetAsync(seed.WorkspaceId, id, ct))!));

        var updated = await docs.UpdateAsync(seed.WorkspaceId, id, null, "Texto novo", "ana", ct);

        Assert.Equal(StructureOutcomeStatus.Ok, updated.Status);
        Assert.Equal("Texto novo", DocService.PlainText(updated.Value!));
    }

    [Fact]
    public async Task SpreadsheetContent_IsNotEditable_ButItCanBeRenamed()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        await using (var db = factory.CreateDbContext())
        {
            db.DocPages.Add(new DocPage { Id = id, WorkspaceId = seed.WorkspaceId, Title = "Custos", Type = DocPageType.Spreadsheet, GridDataJson = "[]", CreatedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(ct);
        }

        var docs = TestDocs.Service(factory);
        Assert.Contains("content", (await docs.UpdateAsync(seed.WorkspaceId, id, null, "x", "ana", ct)).Errors!.Keys);
        Assert.Equal("Custos 2027", (await docs.UpdateAsync(seed.WorkspaceId, id, "Custos 2027", null, "ana", ct)).Value!.Title);
        Assert.Null(DocService.PlainText((await docs.GetAsync(seed.WorkspaceId, id, ct))!));
    }

    [Fact]
    public async Task Delete_ByTheAuthorOrAnAdmin_ClearingChatReferences()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var docs = TestDocs.Service(factory);
        var byAna = (await docs.CreateAsync(seed.WorkspaceId, "Da Ana", null, "ana", ct)).Value!;
        var byBia = (await docs.CreateAsync(seed.WorkspaceId, "Da Bia", null, "bia", ct)).Value!;

        Assert.Equal(StructureOutcomeStatus.Forbidden, (await docs.DeleteAsync(seed.WorkspaceId, byAna.Id, new DocActor("bia", IsAdmin: false), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await docs.DeleteAsync(seed.OtherWorkspaceId, byBia.Id, new DocActor("bia", IsAdmin: true), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Ok, (await docs.DeleteAsync(seed.WorkspaceId, byBia.Id, new DocActor("bia", IsAdmin: false), ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Ok, (await docs.DeleteAsync(seed.WorkspaceId, byAna.Id, new DocActor("bia", IsAdmin: true), ct)).Status);
        Assert.Empty(await docs.ListAsync(seed.WorkspaceId, ct));
    }

    [Fact]
    public async Task Mcp_DocTools_NeedAWriteKey_AndOnlyAdminsDeleteOthersDocs()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory);
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");
        var reader = Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly);

        await Assert.ThrowsAsync<McpException>(() => tools.CreateDoc(reader, "Ata", ct: ct));
        var doc = await tools.CreateDoc(admin, "Ata", "Pauta do dia", ct);
        Assert.Equal("Pauta do dia", (await tools.GetDoc(reader, doc.Id, ct)).Content);
        Assert.Single(await tools.ListDocs(reader, ct));
        Assert.Equal("Pauta revisada", (await tools.UpdateDoc(member, doc.Id, content: "Pauta revisada", ct: ct)).Content);

        Assert.Contains("Owner/Admin", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteDoc(member, doc.Id, confirm: true, ct))).Message);
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.DeleteDoc(admin, doc.Id, ct: ct))).Message);
        Assert.Contains("excluído", await tools.DeleteDoc(admin, doc.Id, confirm: true, ct));
    }
}
