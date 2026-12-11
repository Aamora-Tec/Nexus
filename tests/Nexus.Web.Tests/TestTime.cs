using Microsoft.EntityFrameworkCore;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services;
using Nexus.Web.Services.TimeTracking;

namespace Nexus.Web.Tests;

internal static class TestTime
{
    public static TimeTrackingService Service(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new ContractService(factory, new AuditLogService(factory)), new AuditLogService(factory));
}
