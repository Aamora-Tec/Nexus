using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services;
using Nexus.Web.Services.Collab;

namespace Nexus.Web.Tests;

// DocService com o sequenciador de verdade, sem rede: o que os testes das ferramentas MCP precisam.
internal static class TestDocs
{
    public static DocCollabService Collab(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new DocChangeNotifier(new NullDocChangePublisher(), NullLogger<DocChangeNotifier>.Instance), NullLogger<DocCollabService>.Instance);

    public static DocService Service(IDbContextFactory<AppDbContext> factory) => new(factory, Collab(factory));
}
