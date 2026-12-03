using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services;
using Nexus.Web.Services.Billing;

namespace Nexus.Web.Tests;

/// <summary>
/// Covers starting, pricing and canceling a Pro subscription in Asaas (#96) and the Owner's
/// "Plano e cobrança" page — overview and charges (#54) — with Asaas faked.
/// </summary>
public class BillingServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static BillingService Service(IDbContextFactory<AppDbContext> factory, FakeAsaasGateway gateway, bool configured = true) =>
        new(factory, gateway, Options.Create(BillingTestSupport.Asaas(configured)), new WorkspacePlanService(factory),
            NullLogger<BillingService>.Instance, new FakeTimeProvider(Now), new AuditLogService(factory));

    private static async Task<(Guid WorkspaceId, string OwnerId, string MemberId)> SeedAsync(IDbContextFactory<AppDbContext> factory,
        int extraMembers = 1, string? asaasSubscriptionId = null, int seats = 1, string? asaasCustomerId = null,
        WorkspacePlan? plan = null, SubscriptionStatus status = SubscriptionStatus.Active, DateTime? periodEndUtc = null)
    {
        var workspaceId = Guid.NewGuid();
        var ownerId = Guid.NewGuid().ToString();
        string memberId = "";
        await using var db = factory.CreateDbContext();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "W",
            Slug = $"w-{workspaceId:N}",
            Subscription = new WorkspaceSubscription
            {
                WorkspaceId = workspaceId,
                Plan = plan ?? (asaasSubscriptionId is null ? WorkspacePlan.Starter : WorkspacePlan.Pro),
                Status = status,
                Seats = seats,
                AsaasSubscriptionId = asaasSubscriptionId,
                AsaasCustomerId = asaasCustomerId,
                CurrentPeriodEndUtc = periodEndUtc,
            }
        });
        db.Users.Add(new ApplicationUser { Id = ownerId, Email = "dono@example.com", UserName = "dono@example.com", DisplayName = "Dono" });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = ownerId, Role = WorkspaceRole.Owner });
        for (var i = 0; i < extraMembers; i++)
        {
            memberId = Guid.NewGuid().ToString();
            db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = memberId, Role = WorkspaceRole.Member });
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (workspaceId, ownerId, memberId);
    }

    private static async Task<WorkspaceSubscription> LoadAsync(IDbContextFactory<AppDbContext> factory, Guid workspaceId)
    {
        await using var db = factory.CreateDbContext();
        return await db.WorkspaceSubscriptions.SingleAsync(s => s.WorkspaceId == workspaceId, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Owner_StartsTheSubscription_AndIsSentToTheFirstInvoice()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        gateway.Payments.Add(BillingTestSupport.Payment("pay_1", "PENDING", new DateOnly(2026, 12, 3)));
        var (workspaceId, ownerId, _) = await SeedAsync(factory, extraMembers: 3);
        var ct = TestContext.Current.CancellationToken;

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, ownerId, " Acme Ltda ", BillingTestSupport.ValidCnpj, ct);

        Assert.Null(start.Error);
        Assert.Equal("https://sandbox.asaas.com/i/pay_1", start.Url);
        var customer = Assert.Single(gateway.Customers);
        Assert.Equal(("Acme Ltda", "11222333000181", "dono@example.com", $"workspace:{workspaceId}"), (customer.Name, customer.CpfCnpj, customer.Email, customer.ExternalReference));
        var subscription = Assert.Single(gateway.Subscriptions);
        Assert.Equal(("cus_1", 149m, AsaasCycle.Monthly, new DateOnly(2026, 12, 3)), (subscription.CustomerId, subscription.Value, subscription.Cycle, subscription.NextDueDate));
        Assert.Equal($"workspace:{workspaceId}", subscription.ExternalReference);

        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal(("cus_1", "sub_1", "Acme Ltda", "11222333000181", 4), (sub.AsaasCustomerId, sub.AsaasSubscriptionId, sub.BillingName, sub.BillingDocument, sub.Seats));
        // Not Pro until the webhook says the invoice was paid.
        Assert.Equal(WorkspacePlan.Starter, sub.Plan);
    }

    [Theory]
    [InlineData("Acme", "123")]
    [InlineData("Acme", "111.111.111-11")]
    [InlineData("Acme", "11.222.333/0001-82")]
    [InlineData("", "11.222.333/0001-81")]
    public async Task BadBillingData_IsRefused_BeforeAsaasIsCalled(string name, string document)
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory);

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, ownerId, name, document, TestContext.Current.CancellationToken);

        Assert.Null(start.Url);
        Assert.NotNull(start.Error);
        Assert.Empty(gateway.Customers);
        Assert.Empty(gateway.Subscriptions);
    }

    [Fact]
    public async Task NonOwner_CannotCommitTheWorkspaceToACharge()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, _, memberId) = await SeedAsync(factory);

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, memberId, "Acme", BillingTestSupport.ValidCpf, TestContext.Current.CancellationToken);

        Assert.Null(start.Url);
        Assert.NotNull(start.Error);
        Assert.Empty(gateway.Subscriptions);
    }

    [Fact]
    public async Task BillingOff_DoesNotTalkToAsaas()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory);
        var service = Service(factory, gateway, configured: false);
        var ct = TestContext.Current.CancellationToken;

        Assert.False(service.IsEnabled);
        Assert.Null((await service.StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, ct)).Url);
        await service.SyncSeatsAsync(workspaceId, ct);
        Assert.False((await service.CancelAsync(workspaceId, ownerId, ct)).Ok);
        Assert.Empty(gateway.Subscriptions);
        Assert.Empty(gateway.ValueUpdates);
        Assert.Empty(gateway.Deleted);
    }

    [Fact]
    public async Task AlreadyPro_DoesNotStartAnotherSubscription()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", seats: 2);

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, TestContext.Current.CancellationToken);

        Assert.Null(start.Url);
        Assert.Empty(gateway.Subscriptions);
    }

    // Clicking "Assinar" twice while the first invoice is still open must not open a second
    // subscription: the person is sent back to the same invoice.
    [Fact]
    public async Task SubscriptionAwaitingItsFirstPayment_ReturnsTheSameInvoice()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        gateway.Payments.Add(BillingTestSupport.Payment("pay_1", "PENDING", new DateOnly(2026, 12, 3)));
        var (workspaceId, ownerId, _) = await SeedAsync(factory);
        var service = Service(factory, gateway);
        var ct = TestContext.Current.CancellationToken;

        var first = await service.StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, ct);
        var second = await service.StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, ct);

        Assert.Equal(first.Url, second.Url);
        Assert.Single(gateway.Subscriptions);
        Assert.Single(gateway.Customers);
    }

    // A Pro that was canceled (or refunded) and whose period already ended starts over: the old
    // plan and period must not grant Pro before the first new charge is paid.
    [Fact]
    public async Task SubscribingAgainAfterACanceledPro_StartsFromStarter()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        gateway.Payments.Add(BillingTestSupport.Payment("pay_9", "PENDING", new DateOnly(2026, 12, 3)));
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_old", asaasCustomerId: "cus_old",
            status: SubscriptionStatus.Canceled, periodEndUtc: Now.AddDays(-10).UtcDateTime);

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, TestContext.Current.CancellationToken);

        Assert.Null(start.Error);
        Assert.Empty(gateway.Customers); // the Asaas customer is reused
        Assert.Single(gateway.Subscriptions);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal(("cus_old", "sub_1", WorkspacePlan.Starter, SubscriptionStatus.Active), (sub.AsaasCustomerId, sub.AsaasSubscriptionId, sub.Plan, sub.Status));
        Assert.Null(sub.CurrentPeriodEndUtc);
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(Now.UtcDateTime));
    }

    [Fact]
    public async Task AsaasDown_WhileSubscribing_KeepsTheCustomerForTheRetry()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasCustomerId: "cus_old");
        gateway.Offline = true;

        var start = await Service(factory, gateway).StartSubscriptionAsync(workspaceId, ownerId, "Acme", BillingTestSupport.ValidCpf, TestContext.Current.CancellationToken);

        Assert.Null(start.Url);
        Assert.NotNull(start.Error);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal("cus_old", sub.AsaasCustomerId);
        Assert.Null(sub.AsaasSubscriptionId);
    }

    [Fact]
    public async Task PayingWorkspace_TheValueFollowsTheMemberCount()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, _, _) = await SeedAsync(factory, extraMembers: 11, asaasSubscriptionId: "sub_1", seats: 10);
        var service = Service(factory, gateway);
        var ct = TestContext.Current.CancellationToken;

        await service.SyncSeatsAsync(workspaceId, ct);
        await service.SyncSeatsAsync(workspaceId, ct); // already in step: no second call

        Assert.Equal(("sub_1", 178.80m), Assert.Single(gateway.ValueUpdates));
        Assert.Equal(12, (await LoadAsync(factory, workspaceId)).Seats);
    }

    [Fact]
    public async Task StarterWorkspace_HasNoValueToSync()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, _, _) = await SeedAsync(factory, extraMembers: 4);

        await Service(factory, gateway).SyncSeatsAsync(workspaceId, TestContext.Current.CancellationToken);

        Assert.Empty(gateway.ValueUpdates);
    }

    // #54: cancel keeps Pro until the paid period ends; nothing else has to run for the
    // workspace to become Starter afterwards.
    [Fact]
    public async Task Owner_Cancels_AsaasSubscriptionIsRemoved_ProLastsUntilThePeriodEnds()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var periodEnd = Now.AddDays(20).UtcDateTime;
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", seats: 2, asaasCustomerId: "cus_1", periodEndUtc: periodEnd);

        var (ok, message) = await Service(factory, gateway).CancelAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);

        Assert.True(ok, message);
        Assert.Equal("sub_1", Assert.Single(gateway.Deleted));
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal(SubscriptionStatus.Canceled, sub.Status);
        Assert.Equal(WorkspacePlan.Pro, sub.EffectivePlan(periodEnd.AddSeconds(-1)));
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(periodEnd));
    }

    [Fact]
    public async Task CancelBeforeTheFirstPayment_ForgetsTheSubscription_SoANewOneCanStart()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", plan: WorkspacePlan.Starter);

        var (ok, _) = await Service(factory, gateway).CancelAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);

        Assert.True(ok);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Null(sub.AsaasSubscriptionId);
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(Now.UtcDateTime));
    }

    [Fact]
    public async Task NonOwner_SeesNoBilling_AndCannotCancel()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, _, memberId) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", seats: 2, asaasCustomerId: "cus_1");
        var service = Service(factory, gateway);
        var ct = TestContext.Current.CancellationToken;

        Assert.Null(await service.GetOverviewAsync(workspaceId, memberId, ct));
        var (ok, _) = await service.CancelAsync(workspaceId, memberId, ct);

        Assert.False(ok);
        Assert.Empty(gateway.Deleted);
    }

    [Fact]
    public async Task WorkspaceThatNeverSubscribed_HasNothingToCancel()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var (workspaceId, ownerId, _) = await SeedAsync(factory);
        var service = Service(factory, gateway);
        var ct = TestContext.Current.CancellationToken;

        var overview = await service.GetOverviewAsync(workspaceId, ownerId, ct);
        var (ok, _) = await service.CancelAsync(workspaceId, ownerId, ct);

        Assert.NotNull(overview);
        Assert.False(overview.HasSubscription);
        Assert.Equal(WorkspacePlan.Starter, overview.Plan.EffectivePlan);
        Assert.False(ok);
        Assert.Empty(gateway.Deleted);
    }

    [Fact]
    public async Task Overview_ListsTheCharges_AndCountsTheMembers()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        gateway.Payments.Add(BillingTestSupport.Payment("pay_2", "PENDING", new DateOnly(2027, 1, 3)));
        gateway.Payments.Add(BillingTestSupport.Payment("pay_1", "RECEIVED", new DateOnly(2026, 12, 3)));
        var (workspaceId, ownerId, _) = await SeedAsync(factory, extraMembers: 2, asaasSubscriptionId: "sub_1", seats: 3, asaasCustomerId: "cus_1");

        var overview = await Service(factory, gateway).GetOverviewAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);

        Assert.NotNull(overview);
        Assert.True(overview.HasSubscription);
        Assert.Equal(3, overview.Members);
        Assert.Equal(WorkspacePlan.Pro, overview.Plan.EffectivePlan);
        Assert.Equal(2, overview.Payments!.Count);
        Assert.Equal("pay_2", overview.OpenPayment!.Id);
    }

    // The page must still open when Asaas does not answer: the plan comes from our own table.
    [Fact]
    public async Task AsaasDown_TheOverviewStillLoads_WithoutCharges()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway { Offline = true };
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", seats: 2, asaasCustomerId: "cus_1");

        var overview = await Service(factory, gateway).GetOverviewAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);

        Assert.NotNull(overview);
        Assert.Null(overview.Payments);
        Assert.Null(overview.OpenPayment);
        Assert.Equal(WorkspacePlan.Pro, overview.Plan.EffectivePlan);
    }

    [Fact]
    public async Task BillingOff_TheOverviewNeverCallsAsaas()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway { Offline = true };
        var (workspaceId, ownerId, _) = await SeedAsync(factory, asaasSubscriptionId: "sub_1", seats: 2, asaasCustomerId: "cus_1");

        var overview = await Service(factory, gateway, configured: false).GetOverviewAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);

        Assert.NotNull(overview);
        Assert.False(overview.HasSubscription);
        Assert.Empty(overview.Payments!);
    }

    [Theory]
    [InlineData(1, 149)]
    [InlineData(10, 149)]
    [InlineData(11, 163.90)]
    [InlineData(15, 223.50)]
    public void ProMonthlyAmount_IsTheBasePlusEachPersonOverTen(int seats, double expected) =>
        Assert.Equal((decimal)expected, BillingService.ProMonthlyAmount(seats));

    // An overdue renewal keeps Pro for the grace period after the paid month, then drops it.
    [Fact]
    public void PastDue_KeepsPro_ForTheGracePeriod_ThenStarter()
    {
        var end = new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        var sub = new WorkspaceSubscription { Plan = WorkspacePlan.Pro, Status = SubscriptionStatus.PastDue, CurrentPeriodEndUtc = end };

        Assert.Equal(WorkspacePlan.Pro, sub.EffectivePlan(end.AddDays(6)));
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(end.AddDays(7)));
    }

    [Theory]
    [InlineData("529.982.247-25", "52998224725")]
    [InlineData("52998224725", "52998224725")]
    [InlineData("11.222.333/0001-81", "11222333000181")]
    [InlineData("529.982.247-26", null)]
    [InlineData("111.111.111-11", null)]
    [InlineData("11.222.333/0001-82", null)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    public void BrazilianDocument_AcceptsOnlyRealCpfAndCnpj(string text, string? expected) =>
        Assert.Equal(expected, BrazilianDocument.Normalize(text));

    [Theory]
    [InlineData("52998224725", "529.982.247-25")]
    [InlineData("11222333000181", "11.222.333/0001-81")]
    [InlineData(null, "")]
    public void BrazilianDocument_FormatsForTheScreens(string? digits, string expected) =>
        Assert.Equal(expected, BrazilianDocument.Format(digits));
}
