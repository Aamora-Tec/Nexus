using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nexus.Domain.Entities;
using Nexus.Licensing;
using Nexus.Web.Services.Billing;

namespace Nexus.Web.Tests;

/// <summary>
/// Covers creating a Business order (#96): the customer and the yearly subscription in Asaas,
/// the license id, the invoice e-mail, and the key signed for a paid year.
/// </summary>
public class BusinessOrderServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static BusinessOrderRequest Request(string? tier = "50", DateOnly? startsAt = null, string? document = BillingTestSupport.ValidCnpj) =>
        new("Acme Ltda", document, "Ana", "ana@acme.test", tier, startsAt);

    [Fact]
    public async Task CreatesTheCustomerAndTheYearlySubscription_AndEmailsTheInvoice()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var mailer = new FakeMailer();
        gateway.Payments.Add(BillingTestSupport.Payment("pay_b1", "PENDING", new DateOnly(2027, 1, 10), 9900m));
        var service = BillingTestSupport.BusinessOrders(factory, gateway, mailer, clock: new FakeTimeProvider(Now));

        var result = await service.CreateAsync(Request(startsAt: new DateOnly(2027, 1, 10)), "admin-1", TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        var order = result.Order!;
        var customer = Assert.Single(gateway.Customers);
        Assert.Equal(("Acme Ltda", "11222333000181", "ana@acme.test", $"business:{order.Id}"), (customer.Name, customer.CpfCnpj, customer.Email, customer.ExternalReference));
        var subscription = Assert.Single(gateway.Subscriptions);
        Assert.Equal(("cus_1", 9900m, AsaasCycle.Yearly, new DateOnly(2027, 1, 10)), (subscription.CustomerId, subscription.Value, subscription.Cycle, subscription.NextDueDate));
        Assert.Contains("ACMELTDA-2027", subscription.Description);

        await using var db = factory.CreateDbContext();
        var saved = await db.BusinessOrders.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("ACMELTDA-2027", 50, 9900m, BusinessOrderStatus.AwaitingPayment, "sub_1", "https://sandbox.asaas.com/i/pay_b1", "admin-1"),
            (saved.LicenseId, saved.MaxActiveUsers, saved.AmountBrl, saved.Status, saved.AsaasSubscriptionId, saved.InvoiceUrl, saved.CreatedByUserId));
        Assert.Null(saved.LicenseKey);

        var mail = Assert.Single(mailer.Sent);
        Assert.Equal("ana@acme.test", mail.To);
        Assert.Contains("https://sandbox.asaas.com/i/pay_b1", mail.Text);
        Assert.Contains("11.222.333/0001-81", mail.Text);
        Assert.Single(await db.AuditLogEntries.Where(e => e.Action == AuditAction.BusinessOrderCreated).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnlimitedTier_HasNoCap()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway(), new FakeMailer());

        var result = await service.CreateAsync(Request(tier: "ilimitado"), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Null(result.Order!.MaxActiveUsers);
        Assert.Equal(59900m, result.Order.AmountBrl);
    }

    [Fact]
    public async Task SecondOrderOfTheSameCompanyInTheSameYear_GetsASuffix()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway(), new FakeMailer());
        var ct = TestContext.Current.CancellationToken;

        var first = await service.CreateAsync(Request(), null, ct);
        var second = await service.CreateAsync(Request(), null, ct);

        Assert.Equal("ACMELTDA-2026", first.Order!.LicenseId);
        Assert.Equal("ACMELTDA-2026-2", second.Order!.LicenseId);
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("")]
    [InlineData(null)]
    public async Task UnknownTier_IsRefused(string? tier)
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var service = BillingTestSupport.BusinessOrders(factory, gateway, new FakeMailer());

        var result = await service.CreateAsync(Request(tier: tier), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Order);
        Assert.NotNull(result.Error);
        Assert.Empty(gateway.Customers);
    }

    [Fact]
    public async Task BadDocument_IsRefused_BeforeAsaas()
    {
        var factory = TestDb.CreateFactory();
        var gateway = new FakeAsaasGateway();
        var service = BillingTestSupport.BusinessOrders(factory, gateway, new FakeMailer());

        var result = await service.CreateAsync(Request(document: "11.222.333/0001-82"), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Order);
        Assert.Empty(gateway.Customers);
    }

    [Fact]
    public async Task StartInThePast_IsRefused()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway(), new FakeMailer(), clock: new FakeTimeProvider(Now));

        var result = await service.CreateAsync(Request(startsAt: new DateOnly(2026, 12, 2)), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Order);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task AsaasOff_RefusesTheOrder()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway(), new FakeMailer(), configured: false);

        var result = await service.CreateAsync(Request(), null, TestContext.Current.CancellationToken);

        Assert.False(service.IsEnabled);
        Assert.Null(result.Order);
    }

    // Today in Brasília is still today after 21:00, even though UTC has moved on.
    [Fact]
    public async Task StartToday_LateInTheEvening_IsAccepted()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway(), new FakeMailer(),
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 1, 30, 0, TimeSpan.Zero))); // 22:30 of 3/12 in Brasília

        var result = await service.CreateAsync(Request(startsAt: new DateOnly(2026, 12, 3)), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
    }

    [Fact]
    public async Task AsaasDown_NothingIsStored()
    {
        var factory = TestDb.CreateFactory();
        var service = BillingTestSupport.BusinessOrders(factory, new FakeAsaasGateway { Offline = true }, new FakeMailer());

        var result = await service.CreateAsync(Request(), null, TestContext.Current.CancellationToken);

        Assert.Null(result.Order);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.BusinessOrders.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void IssuedKey_CoversOneYearFromThePaidDueDate_AndVerifiesWithThePublicKey()
    {
        var service = BillingTestSupport.BusinessOrders(TestDb.CreateFactory(), new FakeAsaasGateway(), new FakeMailer(), clock: new FakeTimeProvider(Now));
        var order = new BusinessOrder { LicenseId = "ACME-2027", Company = "Acme", MaxActiveUsers = 25 };

        Assert.True(service.IssuesLicenses);
        Assert.True(service.TryIssueLicense(order, new DateOnly(2027, 1, 10)));

        Assert.True(LicenseKeyCodec.TryDecode(order.LicenseKey, BillingTestSupport.KeyPair.PublicKey, out var claims, out var error), error);
        Assert.Equal(("ACME-2027", "Acme", 25, Now), (claims.LicenseId, claims.Customer, claims.MaxActiveUsers, claims.IssuedAt));
        Assert.Equal(new DateTimeOffset(2028, 1, 10, 0, 0, 0, TimeSpan.Zero), claims.ExpiresAt);
        Assert.Equal(claims.ExpiresAt.AddDays(7), claims.UpdatesUntil);
        Assert.Equal(Now.UtcDateTime, order.LicenseIssuedAtUtc);
    }

    [Fact]
    public void WithoutPrivateKey_NoKeyIsIssued()
    {
        var service = BillingTestSupport.BusinessOrders(TestDb.CreateFactory(), new FakeAsaasGateway(), new FakeMailer(), withPrivateKey: false);
        var order = new BusinessOrder { LicenseId = "ACME-2027", Company = "Acme" };

        Assert.False(service.IssuesLicenses);
        Assert.False(service.TryIssueLicense(order, new DateOnly(2027, 1, 10)));
        Assert.Null(order.LicenseKey);
    }

    // A private key that is not the pair of the embedded public key would mint keys no customer
    // can use: that fails loudly instead of e-mailing a useless key.
    [Fact]
    public void PrivateKeyOfAnotherPair_IsRefused()
    {
        var (otherPrivate, _) = LicenseKeyCodec.GenerateKeyPair();
        var issuer = new Nexus.Web.Services.Licensing.LicenseIssuer(Microsoft.Extensions.Options.Options.Create(
            new Nexus.Web.Services.Licensing.LicenseOptions { PublicKey = BillingTestSupport.KeyPair.PublicKey, PrivateKey = otherPrivate }));
        var claims = new LicenseClaims("X-2027", "X", LicenseClaims.BusinessPlan, 25, Now, Now.AddYears(1), Now.AddYears(1).AddDays(7));

        Assert.Throws<InvalidOperationException>(() => issuer.Issue(claims));
    }

    [Fact]
    public void BusinessPricing_MatchesTheApprovedTable()
    {
        Assert.Equal([5900m, 9900m, 16900m, 34900m, 59900m], BusinessPricing.Tiers.Select(t => t.YearlyAmountBrl));
        Assert.Equal([25, 50, 100, 250, null], BusinessPricing.Tiers.Select(t => t.MaxActiveUsers));
        Assert.Equal(16900m, BusinessPricing.Find("100")!.YearlyAmountBrl);
        Assert.Null(BusinessPricing.Find("75"));
        Assert.Equal("Usuários ativos ilimitados", BusinessPricing.ForCap(null)!.Label);
    }
}
