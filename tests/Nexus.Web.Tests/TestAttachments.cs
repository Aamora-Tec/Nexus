using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services;

namespace Nexus.Web.Tests;

// AttachmentService gravando numa pasta temporária, com os limites de plano escolhidos pelo teste.
internal static class TestAttachments
{
    private sealed class TempEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = contentRoot;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "Nexus.Web.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = contentRoot;
        public string EnvironmentName { get; set; } = "Test";
    }

    public static AttachmentService Service(IDbContextFactory<AppDbContext> factory, bool enforceLimits = false, Dictionary<string, string?>? settings = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-attachment-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(settings ?? []) { ["UPLOADS_PATH"] = "uploads" })
            .Build();
        var plans = new WorkspacePlanService(factory, TimeProvider.System, Options.Create(new PlanOptions { EnforceLimits = enforceLimits }));
        return new AttachmentService(factory, new AttachmentStorageService(new TempEnvironment(root), config), plans, config);
    }
}
