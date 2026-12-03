using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Licensing;
using Nexus.Web.Services;
using Nexus.Web.Services.Billing;
using Nexus.Web.Services.Licensing;

namespace Nexus.Web.Tests;

/// <summary>Asaas, faked: records every call and answers with what the test put in.</summary>
internal sealed class FakeAsaasGateway : IAsaasGateway
{
    public List<AsaasCustomerRequest> Customers { get; } = [];
    public List<AsaasSubscriptionRequest> Subscriptions { get; } = [];
    public List<(string SubscriptionId, decimal Value)> ValueUpdates { get; } = [];
    public List<string> Deleted { get; } = [];
    public List<AsaasPayment> Payments { get; } = [];
    public bool Offline { get; set; }
    public int NextCustomer { get; set; } = 1;
    public int NextSubscription { get; set; } = 1;

    public Task<string> CreateCustomerAsync(AsaasCustomerRequest request, CancellationToken cancellationToken = default)
    {
        FailIfOffline();
        Customers.Add(request);
        return Task.FromResult($"cus_{NextCustomer++}");
    }

    public Task<string> CreateSubscriptionAsync(AsaasSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        FailIfOffline();
        Subscriptions.Add(request);
        return Task.FromResult($"sub_{NextSubscription++}");
    }

    public Task UpdateSubscriptionValueAsync(string subscriptionId, decimal value, CancellationToken cancellationToken = default)
    {
        FailIfOffline();
        ValueUpdates.Add((subscriptionId, value));
        return Task.CompletedTask;
    }

    public Task DeleteSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        FailIfOffline();
        Deleted.Add(subscriptionId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AsaasPayment>> ListPaymentsAsync(string subscriptionId, int limit, CancellationToken cancellationToken = default)
    {
        FailIfOffline();
        return Task.FromResult<IReadOnlyList<AsaasPayment>>(Payments.Take(limit).ToList());
    }

    private void FailIfOffline()
    {
        if (Offline)
        {
            throw new HttpRequestException("Asaas fora do ar");
        }
    }
}

/// <summary>Records what would have been e-mailed instead of talking SMTP.</summary>
internal sealed class FakeMailer() : Mailer(Options.Create(new SmtpOptions()), NullLogger<Mailer>.Instance)
{
    public List<(string To, string Subject, string Text)> Sent { get; } = [];

    public override Task<bool> SendAsync(string toEmail, string subject, string htmlBody, string? textBody = null)
    {
        Sent.Add((toEmail, subject, textBody ?? htmlBody));
        return Task.FromResult(true);
    }
}

internal static class BillingTestSupport
{
    public const string ValidCnpj = "11.222.333/0001-81";
    public const string ValidCpf = "529.982.247-25";
    public const string CommercialInbox = "comercial@aamora.test";

    public static readonly (string PrivateKey, string PublicKey) KeyPair = LicenseKeyCodec.GenerateKeyPair();

    public static AsaasOptions Asaas(bool configured = true) => configured
        ? new AsaasOptions { ApiKey = "key_test", WebhookToken = "token-de-teste-com-32-caracteres!!", BaseUrl = AsaasOptions.SandboxBaseUrl }
        : new AsaasOptions();

    public static LicenseIssuer Issuer(bool withPrivateKey = true) =>
        new(Options.Create(new LicenseOptions
        {
            Enforce = false,
            PublicKey = KeyPair.PublicKey,
            PrivateKey = withPrivateKey ? KeyPair.PrivateKey : null,
        }));

    public static BusinessOrderService BusinessOrders(IDbContextFactory<AppDbContext> factory, FakeAsaasGateway gateway, FakeMailer mailer,
        bool configured = true, bool withPrivateKey = true, TimeProvider? clock = null) =>
        new(factory, gateway, Options.Create(Asaas(configured)), mailer, Issuer(withPrivateKey),
            Options.Create(new CommercialOptions { Email = CommercialInbox }),
            Options.Create(new SupportOptions { Email = "suporte@aamora.test" }),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Docs:SiteUrl"] = "https://docs.nexus.test" }).Build(),
            NullLogger<BusinessOrderService>.Instance, clock, new AuditLogService(factory));

    public sealed class FakeNavigationManager : NavigationManager
    {
        public FakeNavigationManager() => Initialize("https://nexus.test/", "https://nexus.test/");
    }

    public static AsaasPayment Payment(string id, string status, DateOnly dueDate, decimal value = 149m, string? url = null) =>
        new(id, dueDate, value, status, url ?? $"https://sandbox.asaas.com/i/{id}", status is "CONFIRMED" or "RECEIVED" ? dueDate : null, null);

    public static async Task<BusinessOrder> SeedOrderAsync(IDbContextFactory<AppDbContext> factory, string subscriptionId = "sub_b1", DateOnly? startsAt = null, BusinessOrderStatus status = BusinessOrderStatus.AwaitingPayment)
    {
        var order = new BusinessOrder
        {
            Id = Guid.NewGuid(),
            Company = "Acme Ltda",
            Document = "11222333000181",
            ContactName = "Ana",
            ContactEmail = "ana@acme.test",
            MaxActiveUsers = 50,
            AmountBrl = 9900m,
            StartsAt = startsAt ?? new DateOnly(2026, 12, 3),
            LicenseId = "ACMELTDA-2026",
            Status = status,
            AsaasCustomerId = "cus_b1",
            AsaasSubscriptionId = subscriptionId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        await using var db = factory.CreateDbContext();
        db.BusinessOrders.Add(order);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return order;
    }
}
