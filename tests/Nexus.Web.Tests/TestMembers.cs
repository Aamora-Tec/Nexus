using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services;

namespace Nexus.Web.Tests;

// MemberService com convites de verdade e um mailer que só guarda o que seria enviado.
internal static class TestMembers
{
    public static MemberService Service(IDbContextFactory<AppDbContext> factory, FakeMailer? mailer = null, string? publicBaseUrl = "https://nexus.test")
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PUBLIC_BASE_URL"] = publicBaseUrl })
            .Build();
        var invites = new WorkspaceInviteService(factory, mailer ?? new FakeMailer(),
            new PublicUrlBuilder(config, new BillingTestSupport.FakeNavigationManager()));
        return new MemberService(factory, invites, new AuditLogService(factory), config);
    }
}
