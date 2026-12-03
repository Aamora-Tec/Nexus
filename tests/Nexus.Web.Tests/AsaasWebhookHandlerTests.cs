using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Licensing;
using Nexus.Web.Services;
using Nexus.Web.Services.Billing;

namespace Nexus.Web.Tests;

/// <summary>
/// Covers the Asaas webhook (#96): only the right token changes anything, each event applies
/// once, a late older event cannot undo a newer one, charges of other systems on the same Asaas
/// account are ignored, a paid charge turns the workspace Pro for the month starting at its
/// due date, and a paid Business charge issues and e-mails the license key.
/// </summary>
public class AsaasWebhookHandlerTests
{
    private const string Token = "token-de-teste-com-32-caracteres!!";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);

    private static (AsaasWebhookHandler Handler, FakeMailer Mailer, FakeAsaasGateway Gateway) Handler(IDbContextFactory<AppDbContext> factory, bool configured = true, bool withPrivateKey = true)
    {
        var mailer = new FakeMailer();
        var gateway = new FakeAsaasGateway();
        var clock = new FakeTimeProvider(Now);
        var orders = BillingTestSupport.BusinessOrders(factory, gateway, mailer, configured, withPrivateKey, clock);
        return (new AsaasWebhookHandler(factory, Options.Create(BillingTestSupport.Asaas(configured)), gateway, orders,
            NullLogger<AsaasWebhookHandler>.Instance, clock), mailer, gateway);
    }

    // "2026-12-03 10:00:00" is Brasília time: 13:00 UTC.
    private static string Event(string id, string name, string dateCreated, string paymentId, string subscriptionId, string status, string dueDate, decimal value = 149m) =>
        "{\"id\":\"" + id + "\",\"event\":\"" + name + "\",\"dateCreated\":\"" + dateCreated + "\",\"payment\":{\"object\":\"payment\",\"id\":\"" + paymentId +
        "\",\"customer\":\"cus_1\",\"subscription\":\"" + subscriptionId + "\",\"value\":" + value.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"status\":\"" + status + "\",\"dueDate\":\"" + dueDate + "\",\"paymentDate\":\"" + dueDate + "\",\"invoiceUrl\":\"https://sandbox.asaas.com/i/" + paymentId + "\",\"unknownField\":{\"x\":1}}}";

    private static string Confirmed(string id, string dateCreated, string subscriptionId = "sub_1", string paymentId = "pay_1", string dueDate = "2026-12-03") =>
        Event(id, "PAYMENT_CONFIRMED", dateCreated, paymentId, subscriptionId, "CONFIRMED", dueDate);

    private static async Task<Guid> SeedWorkspaceAsync(IDbContextFactory<AppDbContext> factory, string subscriptionId = "sub_1", SubscriptionStatus status = SubscriptionStatus.Active)
    {
        var id = Guid.NewGuid();
        await using var db = factory.CreateDbContext();
        var subscription = WorkspaceSubscription.StartStarter(id, Now.UtcDateTime);
        subscription.AsaasCustomerId = "cus_1";
        subscription.AsaasSubscriptionId = subscriptionId;
        subscription.Status = status;
        db.Workspaces.Add(new Workspace { Id = id, Name = "W", Slug = $"w-{id:N}", Subscription = subscription });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private static async Task<WorkspaceSubscription> LoadAsync(IDbContextFactory<AppDbContext> factory, Guid workspaceId)
    {
        await using var db = factory.CreateDbContext();
        return await db.WorkspaceSubscriptions.SingleAsync(s => s.WorkspaceId == workspaceId, TestContext.Current.CancellationToken);
    }

    private static async Task<BusinessOrder> LoadOrderAsync(IDbContextFactory<AppDbContext> factory, Guid orderId)
    {
        await using var db = factory.CreateDbContext();
        return await db.BusinessOrders.SingleAsync(o => o.Id == orderId, TestContext.Current.CancellationToken);
    }

    private static Task<AsaasWebhookOutcome> Send(AsaasWebhookHandler handler, string payload, string? token = Token) =>
        handler.HandleAsync(payload, token, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ConfirmedCharge_MakesTheWorkspacePro_ForTheMonthStartingAtItsDueDate()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);

        var outcome = await Send(Handler(factory).Handler, Confirmed("evt_1", "2026-12-03 10:00:00"));

        Assert.Equal(AsaasWebhookOutcome.Processed, outcome);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal((WorkspacePlan.Pro, SubscriptionStatus.Active, "pay_1"), (sub.Plan, sub.Status, sub.PaidPaymentId));
        Assert.Equal(new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), sub.CurrentPeriodStartUtc);
        Assert.Equal(new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Utc), sub.CurrentPeriodEndUtc);
        Assert.Equal(new DateTime(2026, 12, 3, 13, 0, 0, DateTimeKind.Utc), sub.AsaasEventAtUtc);
    }

    [Theory]
    [InlineData("outro-token")]
    [InlineData("")]
    [InlineData(null)]
    public async Task BadToken_ChangesNothing(string? token)
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);

        var outcome = await Send(Handler(factory).Handler, Confirmed("evt_1", "2026-12-03 10:00:00"), token);

        Assert.Equal(AsaasWebhookOutcome.InvalidToken, outcome);
        Assert.Equal(WorkspacePlan.Starter, (await LoadAsync(factory, workspaceId)).Plan);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.AsaasWebhookEvents.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BillingOff_AnswersNotConfigured()
    {
        var factory = TestDb.CreateFactory();

        Assert.Equal(AsaasWebhookOutcome.NotConfigured, await Send(Handler(factory, configured: false).Handler, Confirmed("evt_1", "2026-12-03 10:00:00")));
    }

    [Fact]
    public async Task SameEventTwice_IsAppliedOnce()
    {
        var factory = TestDb.CreateFactory();
        await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);
        var payload = Confirmed("evt_1", "2026-12-03 10:00:00");

        Assert.Equal(AsaasWebhookOutcome.Processed, await Send(handler, payload));
        Assert.Equal(AsaasWebhookOutcome.Duplicate, await Send(handler, payload));

        await using var db = factory.CreateDbContext();
        Assert.Single(await db.AsaasWebhookEvents.ToListAsync(TestContext.Current.CancellationToken));
    }

    // The Asaas account has webhooks for other systems too: their charges get a 200 and no change.
    // Not recorded either: the same event may be ours, delivered before our row had the id.
    [Fact]
    public async Task ChargeOfAnUnknownSubscription_IsIgnored_AndNotRecorded()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);

        var outcome = await Send(Handler(factory).Handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_agenda"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        Assert.Equal(WorkspacePlan.Starter, (await LoadAsync(factory, workspaceId)).Plan);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.AsaasWebhookEvents.ToListAsync(TestContext.Current.CancellationToken));
    }

    // Asaas fires PAYMENT_CREATED while our create call is still in flight: the redelivery, after
    // the row has the subscription id, must be looked at again.
    [Fact]
    public async Task EventDeliveredBeforeTheRowExists_IsAppliedWhenRedelivered()
    {
        var factory = TestDb.CreateFactory();
        var (handler, _, _) = Handler(factory);
        var payload = Confirmed("evt_1", "2026-12-03 10:00:00");

        Assert.Equal(AsaasWebhookOutcome.Ignored, await Send(handler, payload));
        var workspaceId = await SeedWorkspaceAsync(factory);

        Assert.Equal(AsaasWebhookOutcome.Processed, await Send(handler, payload));
        Assert.Equal(WorkspacePlan.Pro, (await LoadAsync(factory, workspaceId)).Plan);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"event\":\"PAYMENT_CONFIRMED\"}")]
    [InlineData("[]")]
    public async Task BodyThatIsNotAnEvent_IsIgnored(string payload)
    {
        var factory = TestDb.CreateFactory();

        Assert.Equal(AsaasWebhookOutcome.Ignored, await Send(Handler(factory).Handler, payload));
    }

    [Fact]
    public async Task OverdueRenewal_MarksPastDue_ProLastsSevenDaysPastThePaidMonth()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00"));

        var outcome = await Send(handler, Event("evt_2", "PAYMENT_OVERDUE", "2027-01-04 00:10:00", "pay_2", "sub_1", "OVERDUE", "2027-01-03"));

        Assert.Equal(AsaasWebhookOutcome.Processed, outcome);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal(SubscriptionStatus.PastDue, sub.Status);
        var periodEnd = new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(WorkspacePlan.Pro, sub.EffectivePlan(periodEnd.AddDays(6)));
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(periodEnd.AddDays(7)));
    }

    [Fact]
    public async Task OverdueFirstCharge_LeavesTheWorkspaceStarter()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);

        var outcome = await Send(Handler(factory).Handler, Event("evt_1", "PAYMENT_OVERDUE", "2026-12-04 00:10:00", "pay_1", "sub_1", "OVERDUE", "2026-12-03"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal((WorkspacePlan.Starter, SubscriptionStatus.Active), (sub.Plan, sub.Status));
    }

    [Fact]
    public async Task PayingTheOverdueCharge_RestoresPro_ForTheNewMonth()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00"));
        await Send(handler, Event("evt_2", "PAYMENT_OVERDUE", "2027-01-04 00:10:00", "pay_2", "sub_1", "OVERDUE", "2027-01-03"));

        await Send(handler, Event("evt_3", "PAYMENT_RECEIVED", "2027-01-06 09:00:00", "pay_2", "sub_1", "RECEIVED", "2027-01-03"));

        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal((SubscriptionStatus.Active, "pay_2"), (sub.Status, sub.PaidPaymentId));
        Assert.Equal(new DateTime(2027, 2, 3, 0, 0, 0, DateTimeKind.Utc), sub.CurrentPeriodEndUtc);
    }

    // Asaas does not promise delivery order: a "confirmed" created before the "overdue" that
    // already arrived must not bring the workspace back to good standing.
    [Fact]
    public async Task OlderEventArrivingLate_DoesNotUndoANewerOne()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00"));
        await Send(handler, Event("evt_3", "PAYMENT_OVERDUE", "2027-01-04 00:10:00", "pay_2", "sub_1", "OVERDUE", "2027-01-03"));

        var outcome = await Send(handler, Event("evt_2", "PAYMENT_CONFIRMED", "2026-12-20 10:00:00", "pay_1", "sub_1", "CONFIRMED", "2026-12-03"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        Assert.Equal(SubscriptionStatus.PastDue, (await LoadAsync(factory, workspaceId)).Status);
    }

    [Fact]
    public async Task RefundOfTheChargeThatPaidThePeriod_EndsProNow()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);
        var (handler, _, gateway) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00"));

        await Send(handler, Event("evt_2", "PAYMENT_REFUNDED", "2026-12-10 10:00:00", "pay_1", "sub_1", "REFUNDED", "2026-12-03"));

        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal(SubscriptionStatus.Canceled, sub.Status);
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(Now.UtcDateTime));
        // And the recurrence stops in Asaas, or it would invoice next month.
        Assert.Equal("sub_1", Assert.Single(gateway.Deleted));
    }

    [Fact]
    public async Task RefundOfSomeOtherCharge_ChangesNothing()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00"));

        var outcome = await Send(handler, Event("evt_2", "PAYMENT_REFUNDED", "2026-12-10 10:00:00", "pay_old", "sub_1", "REFUNDED", "2026-11-03"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        Assert.Equal(SubscriptionStatus.Active, (await LoadAsync(factory, workspaceId)).Status);
    }

    // The owner canceled, then a boleto issued before that got paid: the paid month counts, the
    // cancellation stands.
    [Fact]
    public async Task ChargePaidAfterCancellation_ExtendsThePeriod_KeepsItCanceled()
    {
        var factory = TestDb.CreateFactory();
        var workspaceId = await SeedWorkspaceAsync(factory, status: SubscriptionStatus.Canceled);

        await Send(Handler(factory).Handler, Confirmed("evt_1", "2026-12-03 10:00:00"));

        var sub = await LoadAsync(factory, workspaceId);
        Assert.Equal((WorkspacePlan.Pro, SubscriptionStatus.Canceled), (sub.Plan, sub.Status));
        Assert.Equal(WorkspacePlan.Pro, sub.EffectivePlan(new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(WorkspacePlan.Starter, sub.EffectivePlan(new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task UnhandledPaymentEvent_IsIgnored_ButRecorded()
    {
        var factory = TestDb.CreateFactory();
        await SeedWorkspaceAsync(factory);
        var (handler, _, _) = Handler(factory);

        var outcome = await Send(handler, Event("evt_1", "PAYMENT_BANK_SLIP_VIEWED", "2026-12-03 10:00:00", "pay_1", "sub_1", "PENDING", "2026-12-03"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        Assert.Equal(AsaasWebhookOutcome.Duplicate, await Send(handler, Event("evt_1", "PAYMENT_BANK_SLIP_VIEWED", "2026-12-03 10:00:00", "pay_1", "sub_1", "PENDING", "2026-12-03")));
    }

    // ----- Business orders -----

    [Fact]
    public async Task PaidBusinessCharge_IssuesTheLicenseForOneYear_AndEmailsIt()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, _) = Handler(factory);

        var outcome = await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1", dueDate: "2026-12-03"));

        Assert.Equal(AsaasWebhookOutcome.Processed, outcome);
        var saved = await LoadOrderAsync(factory, order.Id);
        Assert.Equal((BusinessOrderStatus.Paid, "pay_b1"), (saved.Status, saved.PaidPaymentId));
        Assert.True(LicenseKeyCodec.TryDecode(saved.LicenseKey, BillingTestSupport.KeyPair.PublicKey, out var claims, out var error), error);
        Assert.Equal(("ACMELTDA-2026", "Acme Ltda", LicenseClaims.BusinessPlan, 50), (claims.LicenseId, claims.Customer, claims.Plan, claims.MaxActiveUsers));
        Assert.Equal(new DateTimeOffset(2027, 12, 3, 0, 0, 0, TimeSpan.Zero), claims.ExpiresAt);
        Assert.Equal(claims.ExpiresAt + LicenseClaims.DefaultUpdateGrace, claims.UpdatesUntil);
        Assert.Equal(claims.ExpiresAt.UtcDateTime, saved.LicenseExpiresAtUtc);

        var toContact = Assert.Single(mailer.Sent, m => m.To == "ana@acme.test");
        Assert.Contains(saved.LicenseKey!, toContact.Text);
        Assert.Contains("https://docs.nexus.test/self-hosted/instalacao/", toContact.Text);
        var toCommercial = Assert.Single(mailer.Sent, m => m.To == BillingTestSupport.CommercialInbox);
        Assert.Contains("token", toCommercial.Text);
    }

    [Fact]
    public async Task PaidBusinessCharge_WithoutPrivateKey_IsPendingTheCli_AndTellsTheCommercialInbox()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, _) = Handler(factory, withPrivateKey: false);

        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1"));

        var saved = await LoadOrderAsync(factory, order.Id);
        Assert.Equal(BusinessOrderStatus.PaidLicensePending, saved.Status);
        Assert.Null(saved.LicenseKey);
        var mail = Assert.Single(mailer.Sent);
        Assert.Equal(BillingTestSupport.CommercialInbox, mail.To);
        Assert.Contains("nexus-license issue", mail.Text);
        Assert.Contains("--license-id ACMELTDA-2026", mail.Text);
        Assert.Contains("--max-users 50", mail.Text);
    }

    // CONFIRMED then RECEIVED arrive for the same boleto: one key, one pair of e-mails.
    [Fact]
    public async Task ConfirmedThenReceived_ForTheSameCharge_IssuesOnce()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, _) = Handler(factory);

        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1"));
        var key = (await LoadOrderAsync(factory, order.Id)).LicenseKey;
        var outcome = await Send(handler, Event("evt_2", "PAYMENT_RECEIVED", "2026-12-04 10:00:00", "pay_b1", "sub_b1", "RECEIVED", "2026-12-03"));

        Assert.Equal(AsaasWebhookOutcome.Ignored, outcome);
        Assert.Equal(key, (await LoadOrderAsync(factory, order.Id)).LicenseKey);
        Assert.Equal(2, mailer.Sent.Count);
    }

    [Fact]
    public async Task RenewalCharge_IssuesTheNextYearsKey()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, _) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1", dueDate: "2026-12-03"));

        var created = await Send(handler, Event("evt_2", "PAYMENT_CREATED", "2027-10-24 03:00:00", "pay_b2", "sub_b1", "PENDING", "2027-12-03", 9900m));
        await Send(handler, Event("evt_3", "PAYMENT_CONFIRMED", "2027-12-01 10:00:00", "pay_b2", "sub_b1", "CONFIRMED", "2027-12-03", 9900m));

        Assert.Equal(AsaasWebhookOutcome.Processed, created);
        var saved = await LoadOrderAsync(factory, order.Id);
        Assert.Equal("https://sandbox.asaas.com/i/pay_b2", saved.InvoiceUrl);
        Assert.True(LicenseKeyCodec.TryDecode(saved.LicenseKey, BillingTestSupport.KeyPair.PublicKey, out var claims, out _));
        Assert.Equal(new DateTimeOffset(2028, 12, 3, 0, 0, 0, TimeSpan.Zero), claims!.ExpiresAt);
        // Renewal invoice to the contact, then the new key and the commercial reminder.
        Assert.Contains(mailer.Sent, m => m.To == "ana@acme.test" && m.Subject.Contains("Renovação"));
        Assert.Equal(2, mailer.Sent.Count(m => m.To == "ana@acme.test" && m.Subject.Contains("chave de licença")));
    }

    [Fact]
    public async Task OverdueBusinessCharge_MarksTheOrderOverdue()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);

        await Send(Handler(factory).Handler, Event("evt_1", "PAYMENT_OVERDUE", "2026-12-04 00:10:00", "pay_b1", "sub_b1", "OVERDUE", "2026-12-03", 9900m));

        Assert.Equal(BusinessOrderStatus.Overdue, (await LoadOrderAsync(factory, order.Id)).Status);
    }

    [Fact]
    public async Task RefundedBusinessCharge_CancelsTheOrder_AndTellsTheCommercialInbox()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, gateway) = Handler(factory);
        await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1"));

        await Send(handler, Event("evt_2", "PAYMENT_REFUNDED", "2026-12-10 10:00:00", "pay_b1", "sub_b1", "REFUNDED", "2026-12-03", 9900m));

        Assert.Equal(BusinessOrderStatus.Canceled, (await LoadOrderAsync(factory, order.Id)).Status);
        Assert.Equal("sub_b1", Assert.Single(gateway.Deleted));
        Assert.Contains(mailer.Sent, m => m.To == BillingTestSupport.CommercialInbox && m.Subject.Contains("estornado"));
    }

    // The CLI command in the reminder must cover the year that was just paid, not the first one.
    [Fact]
    public async Task RenewalPaid_WithoutPrivateKey_TheCliCommandExpiresAYearAfterTheRenewal()
    {
        var factory = TestDb.CreateFactory();
        await BillingTestSupport.SeedOrderAsync(factory);
        var (handler, mailer, _) = Handler(factory, withPrivateKey: false);

        await Send(handler, Event("evt_1", "PAYMENT_CONFIRMED", "2027-12-01 10:00:00", "pay_b2", "sub_b1", "CONFIRMED", "2027-12-03", 9900m));

        var mail = Assert.Single(mailer.Sent);
        Assert.Contains("--expires 2028-12-03", mail.Text);
    }

    // A private key that does not match the embedded public key must not fail the webhook (Asaas
    // would pause the queue): the order is paid, the key goes through the CLI.
    [Fact]
    public async Task IssuerFailure_LeavesTheOrderPaidPendingTheCli()
    {
        var factory = TestDb.CreateFactory();
        var order = await BillingTestSupport.SeedOrderAsync(factory);
        var mailer = new FakeMailer();
        var gateway = new FakeAsaasGateway();
        var (otherPrivate, _) = LicenseKeyCodec.GenerateKeyPair();
        var issuer = new Nexus.Web.Services.Licensing.LicenseIssuer(Options.Create(
            new Nexus.Web.Services.Licensing.LicenseOptions { PublicKey = BillingTestSupport.KeyPair.PublicKey, PrivateKey = otherPrivate }));
        var orders = new BusinessOrderService(factory, gateway, Options.Create(BillingTestSupport.Asaas()), mailer, issuer,
            Options.Create(new CommercialOptions { Email = BillingTestSupport.CommercialInbox }), Options.Create(new SupportOptions()),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<BusinessOrderService>.Instance, new FakeTimeProvider(Now));
        var handler = new AsaasWebhookHandler(factory, Options.Create(BillingTestSupport.Asaas()), gateway, orders, NullLogger<AsaasWebhookHandler>.Instance, new FakeTimeProvider(Now));

        var outcome = await Send(handler, Confirmed("evt_1", "2026-12-03 10:00:00", subscriptionId: "sub_b1", paymentId: "pay_b1"));

        Assert.Equal(AsaasWebhookOutcome.Processed, outcome);
        var saved = await LoadOrderAsync(factory, order.Id);
        Assert.Equal((BusinessOrderStatus.PaidLicensePending, "pay_b1"), (saved.Status, saved.PaidPaymentId));
        Assert.Null(saved.LicenseKey);
        Assert.Contains(mailer.Sent, m => m.To == BillingTestSupport.CommercialInbox && m.Text.Contains("nexus-license issue"));
    }
}
