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

public class MemberServiceTests
{
    private sealed record Seed(Guid WorkspaceId, Guid OtherWorkspaceId);

    private static async Task<Seed> SeedAsync(IDbContextFactory<AppDbContext> factory)
    {
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid());
        await using var db = factory.CreateDbContext();
        db.Users.AddRange(
            new ApplicationUser { Id = "dona", UserName = "dona", Email = "dona@acme.com.br", NormalizedEmail = "DONA@ACME.COM.BR", DisplayName = "Dona" },
            new ApplicationUser { Id = "ana", UserName = "ana", Email = "ana@acme.com.br", NormalizedEmail = "ANA@ACME.COM.BR", DisplayName = "Ana" },
            new ApplicationUser { Id = "bia", UserName = "bia", Email = "bia@acme.com.br", NormalizedEmail = "BIA@ACME.COM.BR", DisplayName = "Bia" });
        db.Workspaces.AddRange(
            new Workspace { Id = seed.WorkspaceId, Name = "Acme", Slug = "acme", CreatedAtUtc = DateTime.UtcNow },
            new Workspace { Id = seed.OtherWorkspaceId, Name = "Outra", Slug = "outra", CreatedAtUtc = DateTime.UtcNow });
        db.WorkspaceMembers.AddRange(
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "dona", Role = WorkspaceRole.Owner, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "ana", Role = WorkspaceRole.Admin, JoinedAtUtc = DateTime.UtcNow },
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = seed.WorkspaceId, UserId = "bia", Role = WorkspaceRole.Member, JoinedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return seed;
    }

    private static ClaimsPrincipal Principal(Guid workspaceId, string creator = "ana", ApiKeyScope scope = ApiKeyScope.ReadWrite, Guid? keyId = null) =>
        new(new ClaimsIdentity(
        [
            new Claim(ApiKeyClaims.KeyId, (keyId ?? Guid.NewGuid()).ToString()),
            new Claim(ApiKeyClaims.WorkspaceId, workspaceId.ToString()),
            new Claim(ApiKeyClaims.KeyName, "RH"),
            new Claim(ApiKeyClaims.CreatedByUserId, creator),
            new Claim(ApiKeyClaims.Scope, scope.ToString()),
            new Claim(ApiKeyClaims.ApiAccessAllowed, "true"),
            new Claim(ApiKeyClaims.WorkspaceArchived, "false"),
        ], ApiKeyAuthenticationHandler.SchemeName));

    private static NexusTools Tools(IDbContextFactory<AppDbContext> factory, MemberService members) =>
        new(factory, new WorkItemService(factory, new WorkItemQueryService(factory)), new CheckinService(factory), new CommentService(factory), new TrashService(factory),
            new SpaceService(factory), new ListService(factory), new LabelService(factory), new CustomFieldService(factory),
            new SprintService(factory, new WorkItemQueryService(factory)), TestDocs.Service(factory), WebhookServiceTests.Service(factory), TestAttachments.Service(factory), members, TestTime.Service(factory),
            new IntegrationAdminGuard(factory), new ConfigurationBuilder().Build());

    private static readonly MemberActor Ana = new("ana", Guid.NewGuid());

    [Fact]
    public async Task Invite_SendsTheEmail_RecordsAPendingInvite_AndAudits()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var mailer = new FakeMailer();
        var members = TestMembers.Service(factory, mailer);

        var invited = await members.InviteAsync(seed.WorkspaceId, " nova@acme.com.br ", WorkspaceRole.Admin, Ana, ct);

        Assert.Equal(StructureOutcomeStatus.Ok, invited.Status);
        Assert.Equal(WorkspaceRole.Admin, invited.Value!.Role);
        Assert.Equal("nova@acme.com.br", Assert.Single(mailer.Sent).To);
        Assert.Contains("https://nexus.test/convite/", mailer.Sent[0].Text);
        Assert.Single(await members.ListInvitesAsync(seed.WorkspaceId, ct));
        await using var db = factory.CreateDbContext();
        Assert.False(await db.WorkspaceMembers.AnyAsync(m => m.User.Email == "nova@acme.com.br", ct));
        Assert.Equal(Ana.ApiKeyId, (await db.AuditLogEntries.SingleAsync(a => a.Action == AuditAction.WorkspaceInviteSent, ct)).ActorApiKeyId);
    }

    [Fact]
    public async Task Invite_NeverAsOwner_NorForMembers_NorWithABadEmail()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var members = TestMembers.Service(factory);

        Assert.Contains("role", (await members.InviteAsync(seed.WorkspaceId, "nova@acme.com.br", WorkspaceRole.Owner, Ana, ct)).Errors!.Keys);
        Assert.Contains("email", (await members.InviteAsync(seed.WorkspaceId, "bia@acme.com.br", WorkspaceRole.Member, Ana, ct)).Errors!.Keys);
        Assert.Contains("email", (await members.InviteAsync(seed.WorkspaceId, "não é e-mail", WorkspaceRole.Member, Ana, ct)).Errors!.Keys);
        Assert.Equal(StructureOutcomeStatus.Invalid, (await TestMembers.Service(factory, publicBaseUrl: null).InviteAsync(seed.WorkspaceId, "nova@acme.com.br", WorkspaceRole.Member, Ana, ct)).Status);
        Assert.Empty(await members.ListInvitesAsync(seed.WorkspaceId, ct));
    }

    [Fact]
    public async Task CancelInvite_IsScopedToTheWorkspace()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var members = TestMembers.Service(factory);
        var invite = (await members.InviteAsync(seed.WorkspaceId, "nova@acme.com.br", WorkspaceRole.Member, Ana, ct)).Value!;

        Assert.False(await members.CancelInviteAsync(seed.OtherWorkspaceId, invite.Id, Ana, ct));
        Assert.True(await members.CancelInviteAsync(seed.WorkspaceId, invite.Id, Ana, ct));
        Assert.Empty(await members.ListInvitesAsync(seed.WorkspaceId, ct));
    }

    [Fact]
    public async Task RoleChanges_NeverTouchOwners_NorPromoteToOwner()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var members = TestMembers.Service(factory);

        Assert.Equal(WorkspaceRole.Admin, (await members.ChangeRoleAsync(seed.WorkspaceId, "bia", WorkspaceRole.Admin, Ana, ct)).Value!.Role);
        Assert.Contains("role", (await members.ChangeRoleAsync(seed.WorkspaceId, "bia", WorkspaceRole.Owner, Ana, ct)).Errors!.Keys);
        Assert.Equal(StructureOutcomeStatus.Forbidden, (await members.ChangeRoleAsync(seed.WorkspaceId, "dona", WorkspaceRole.Member, Ana, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await members.ChangeRoleAsync(seed.OtherWorkspaceId, "bia", WorkspaceRole.Member, Ana, ct)).Status);
    }

    [Fact]
    public async Task Remove_NeverOwners_NorTheKeysCreator()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var members = TestMembers.Service(factory);

        Assert.Equal(StructureOutcomeStatus.Forbidden, (await members.RemoveAsync(seed.WorkspaceId, "dona", Ana, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Forbidden, (await members.RemoveAsync(seed.WorkspaceId, "ana", Ana, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.NotFound, (await members.RemoveAsync(seed.OtherWorkspaceId, "bia", Ana, ct)).Status);
        Assert.Equal(StructureOutcomeStatus.Ok, (await members.RemoveAsync(seed.WorkspaceId, "bia", Ana, ct)).Status);

        await using var db = factory.CreateDbContext();
        Assert.Equal(["ana", "dona"], await db.WorkspaceMembers.Where(m => m.WorkspaceId == seed.WorkspaceId).Select(m => m.UserId).OrderBy(u => u).ToListAsync(ct));
        Assert.True(await db.AuditLogEntries.AnyAsync(a => a.Action == AuditAction.WorkspaceMemberRemoved && a.ActorApiKeyId == Ana.ApiKeyId, ct));
    }

    [Fact]
    public async Task Mcp_MemberToolsAreForAdmins()
    {
        var factory = TestDb.CreateFactory();
        var seed = await SeedAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(factory, TestMembers.Service(factory));
        var admin = Principal(seed.WorkspaceId);
        var member = Principal(seed.WorkspaceId, creator: "bia");

        await Assert.ThrowsAsync<McpException>(() => tools.InviteMember(member, "nova@acme.com.br", ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.ListInvites(Principal(seed.WorkspaceId, scope: ApiKeyScope.ReadOnly), ct));
        var invited = await tools.InviteMember(admin, "nova@acme.com.br", ct: ct);
        Assert.True(invited.EmailSent);
        Assert.Single(await tools.ListInvites(admin, ct));
        Assert.Equal("Convite cancelado.", await tools.CancelInvite(admin, invited.Invite.Id, ct));

        Assert.Equal(WorkspaceRole.Admin, (await tools.SetMemberRole(admin, "bia", WorkspaceRole.Admin, ct)).Role);
        await Assert.ThrowsAsync<McpException>(() => tools.SetMemberRole(admin, "dona", WorkspaceRole.Member, ct));
        Assert.Contains("confirm", (await Assert.ThrowsAsync<McpException>(() => tools.RemoveMember(admin, "bia", ct: ct))).Message);
        Assert.Contains("Bia", await tools.RemoveMember(admin, "bia", confirm: true, ct));
    }
}
