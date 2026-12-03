using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services.Billing;

/// <param name="Url">Where to send the person (the Asaas invoice page), when it worked.</param>
/// <param name="Error">What to tell the person, when it did not.</param>
public sealed record CheckoutStart(string? Url, string? Error);

/// <summary>
/// What the "Plano e cobrança" page shows the Owner (#54, #96). <see cref="Payments"/> is null
/// when Asaas could not be reached: the rest of the page still works from the local subscription.
/// </summary>
public sealed record BillingOverview(
    WorkspacePlanInfo Plan,
    int Members,
    bool HasSubscription,
    IReadOnlyList<AsaasPayment>? Payments,
    string? BillingName,
    string? BillingDocument)
{
    /// <summary>The charge waiting to be paid (the oldest one), if any.</summary>
    public AsaasPayment? OpenPayment => Payments is null ? null : AsaasPayment.OldestOpen(Payments);
}

/// <summary>
/// Paying for the Pro plan (#96): opens a monthly Asaas subscription for a workspace, keeps its
/// value in step with the members, and cancels it. The plan itself only changes when Asaas
/// confirms a payment, through <see cref="AsaasWebhookHandler"/> — never because someone came
/// back from the invoice page.
/// </summary>
public class BillingService(
    IDbContextFactory<AppDbContext> dbFactory,
    IAsaasGateway gateway,
    IOptions<AsaasOptions> options,
    WorkspacePlanService plans,
    ILogger<BillingService> logger,
    TimeProvider? timeProvider = null,
    AuditLogService? audit = null)
{
    // What the Pro plan costs, as the pages show it. The Nexus does the arithmetic and tells
    // Asaas the resulting value of the subscription; keep the landing in step.
    public const string ProBasePrice = "R$ 149";
    public const int ProIncludedSeats = 10;
    public const string ProExtraSeatPrice = "R$ 14,90";
    private const decimal ProBaseAmount = 149m;
    private const decimal ProExtraSeatAmount = 14.90m;
    private const int PaymentsShown = 12;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    /// <summary>What a month of Pro costs for this many people.</summary>
    public static decimal ProMonthlyAmount(int seats) =>
        ProBaseAmount + Math.Max(0, seats - ProIncludedSeats) * ProExtraSeatAmount;

    public bool IsEnabled => options.Value.IsConfigured;

    /// <summary>Relative path of the "Plano e cobrança" page of a workspace.</summary>
    public static string BillingPath(Guid workspaceId) => $"workspaces/{workspaceId}/billing";

    /// <summary>
    /// Starts the Pro subscription: creates the customer (once) and a monthly subscription in
    /// Asaas and returns the invoice page of the first charge. The workspace stays Starter until
    /// the webhook says that charge was paid.
    /// </summary>
    public async Task<CheckoutStart> StartSubscriptionAsync(Guid workspaceId, string userId, string? billingName, string? billingDocument, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return new CheckoutStart(null, "A assinatura do plano Pro ainda não está disponível.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // Only the Owner commits the workspace to a recurring charge.
        if (!await IsOwnerAsync(db, workspaceId, userId, cancellationToken))
        {
            return new CheckoutStart(null, "Só o dono do workspace pode assinar o plano Pro.");
        }

        var plan = await plans.GetAsync(db, workspaceId, cancellationToken);
        if (plan.EffectivePlan != WorkspacePlan.Starter || plan.OwnedByUnlimitedAccount)
        {
            return new CheckoutStart(null, "Este workspace já tem os recursos do plano Pro.");
        }

        var name = billingName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > WorkspaceSubscription.MaxBillingNameLength)
        {
            return new CheckoutStart(null, "Informe o nome ou a razão social de quem paga.");
        }

        var document = BrazilianDocument.Normalize(billingDocument);
        if (document is null)
        {
            return new CheckoutStart(null, "Informe um CPF ou CNPJ válido.");
        }

        var workspace = await db.Workspaces
            .Where(w => w.Id == workspaceId)
            .Select(w => new { w.Name, w.Subscription })
            .FirstOrDefaultAsync(cancellationToken);
        if (workspace is null)
        {
            return new CheckoutStart(null, "Workspace não encontrado.");
        }

        var subscription = workspace.Subscription;
        if (subscription is null)
        {
            subscription = WorkspaceSubscription.StartStarter(workspaceId, clock.GetUtcNow().UtcDateTime);
            db.WorkspaceSubscriptions.Add(subscription);
        }

        subscription.BillingName = name;
        subscription.BillingDocument = document;

        // A subscription whose first charge is still open: send the person back to it instead of
        // opening a second one.
        if (subscription.AsaasSubscriptionId is { } pendingId && subscription.Status != SubscriptionStatus.Canceled)
        {
            await db.SaveChangesAsync(cancellationToken);
            var open = await OpenPaymentUrlAsync(pendingId, cancellationToken);
            return open is null
                ? new CheckoutStart(null, "A assinatura já foi criada e a fatura ainda não apareceu. Recarregue a página em instantes.")
                : new CheckoutStart(open, null);
        }

        var seats = Math.Max(1, await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == workspaceId, cancellationToken));
        var email = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(cancellationToken);
        var reference = $"workspace:{workspaceId}";

        try
        {
            subscription.AsaasCustomerId ??= await gateway.CreateCustomerAsync(
                new AsaasCustomerRequest(name, document, email, reference), cancellationToken);

            subscription.AsaasSubscriptionId = await gateway.CreateSubscriptionAsync(new AsaasSubscriptionRequest(
                subscription.AsaasCustomerId,
                ProMonthlyAmount(seats),
                AsaasCycle.Monthly,
                // Due today (Brasília, which is what Asaas compares against): the person pays now
                // and the period starts now.
                AsaasDates.Today(clock),
                $"Nexus Pro · {workspace.Name}",
                reference), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao criar a assinatura do workspace {WorkspaceId} no Asaas.", workspaceId);
            // The customer may have been created: keep its id so the retry does not create another.
            await db.SaveChangesAsync(cancellationToken);
            return new CheckoutStart(null, "Não foi possível abrir o pagamento agora. Tente de novo em instantes.");
        }

        // A fresh start, also after a canceled or refunded Pro whose period already ended: the
        // old plan and period must not count until the first charge of this subscription is paid.
        subscription.Seats = seats;
        subscription.Plan = WorkspacePlan.Starter;
        subscription.Status = SubscriptionStatus.Active;
        subscription.CurrentPeriodStartUtc = null;
        subscription.CurrentPeriodEndUtc = null;
        subscription.PaidPaymentId = null;
        subscription.AsaasEventAtUtc = null;
        subscription.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);

        var url = await OpenPaymentUrlAsync(subscription.AsaasSubscriptionId, cancellationToken);
        return url is null
            ? new CheckoutStart(null, "A assinatura foi criada e a fatura ainda não apareceu. Recarregue a página em instantes.")
            : new CheckoutStart(url, null);
    }

    /// <summary>
    /// Everything the "Plano e cobrança" page shows (#54), or null when the user is not the
    /// Owner — only who pays sees what is paid.
    /// </summary>
    public async Task<BillingOverview?> GetOverviewAsync(Guid workspaceId, string userId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsOwnerAsync(db, workspaceId, userId, cancellationToken))
        {
            return null;
        }

        var plan = await plans.GetAsync(db, workspaceId, cancellationToken);
        var members = await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == workspaceId, cancellationToken);
        var subscriptionId = IsEnabled ? plan.Subscription?.AsaasSubscriptionId : null;

        IReadOnlyList<AsaasPayment>? payments = [];
        if (subscriptionId is not null)
        {
            try
            {
                payments = await gateway.ListPaymentsAsync(subscriptionId, PaymentsShown, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Falha ao buscar as cobranças do workspace {WorkspaceId}.", workspaceId);
                payments = null;
            }
        }

        return new BillingOverview(plan, members, HasSubscription: subscriptionId is not null, payments,
            plan.Subscription?.BillingName, plan.Subscription?.BillingDocument);
    }

    /// <summary>
    /// Cancels the subscription in Asaas (its open charges go with it; paid ones stay). Pro
    /// lasts until the end of the period already paid for, then
    /// <see cref="WorkspaceSubscription.EffectivePlan"/> drops the workspace to Starter.
    /// </summary>
    public async Task<(bool Ok, string Message)> CancelAsync(Guid workspaceId, string userId, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return (false, "A cobrança do plano Pro ainda não está disponível.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsOwnerAsync(db, workspaceId, userId, cancellationToken))
        {
            return (false, "Só o dono do workspace pode cancelar a assinatura.");
        }

        var subscription = await db.WorkspaceSubscriptions.FirstOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
        if (subscription?.AsaasSubscriptionId is not { } subscriptionId || subscription.Status == SubscriptionStatus.Canceled)
        {
            return (false, "Este workspace não tem uma assinatura para cancelar.");
        }

        try
        {
            await gateway.DeleteSubscriptionAsync(subscriptionId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao cancelar a assinatura do workspace {WorkspaceId} no Asaas.", workspaceId);
            return (false, "Não foi possível cancelar agora. Tente de novo em instantes.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.UpdatedAtUtc = now;
        if (subscription.Plan == WorkspacePlan.Starter)
        {
            // Never paid: nothing to keep until the end of a period, and a new "Assinar o Pro"
            // starts a fresh subscription.
            subscription.AsaasSubscriptionId = null;
        }
        await db.SaveChangesAsync(cancellationToken);

        if (audit is not null)
        {
            await audit.LogAsync(userId, AuditAction.WorkspaceSubscriptionCanceled, workspaceId.ToString(), subscriptionId, cancellationToken);
        }

        return subscription.Plan == WorkspacePlan.Pro && subscription.CurrentPeriodEndUtc is { } end && end > now
            ? (true, $"Assinatura cancelada. O Pro continua até {end.ToLocalTime():dd/MM/yyyy}; depois o workspace volta ao Starter.")
            : (true, "Assinatura cancelada.");
    }

    private static Task<bool> IsOwnerAsync(AppDbContext db, Guid workspaceId, string userId, CancellationToken cancellationToken) =>
        db.WorkspaceMembers.AnyAsync(
            m => m.WorkspaceId == workspaceId && m.UserId == userId && m.Role == WorkspaceRole.Owner, cancellationToken);

    /// <summary>
    /// Brings the value of a paying workspace's subscription to its current member count. Called
    /// after someone joins or leaves; best effort — the membership change already happened and
    /// must not fail because Asaas is slow, and the next change corrects the value. Asaas has no
    /// proration: the new value applies to the next charge (and to one still open).
    /// </summary>
    public async Task SyncSeatsAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var subscription = await db.WorkspaceSubscriptions.FirstOrDefaultAsync(s => s.WorkspaceId == workspaceId, cancellationToken);
            if (subscription?.AsaasSubscriptionId is not { } subscriptionId || subscription.Status == SubscriptionStatus.Canceled)
            {
                return;
            }

            var members = Math.Max(1, await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == workspaceId, cancellationToken));
            if (members == subscription.Seats)
            {
                return;
            }

            await gateway.UpdateSubscriptionValueAsync(subscriptionId, ProMonthlyAmount(members), cancellationToken);
            subscription.Seats = members;
            subscription.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao atualizar o valor da assinatura do workspace {WorkspaceId}.", workspaceId);
        }
    }

    private async Task<string?> OpenPaymentUrlAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            return AsaasPayment.OldestOpen(await gateway.ListPaymentsAsync(subscriptionId, PaymentsShown, cancellationToken))?.InvoiceUrl;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao buscar a fatura da assinatura {SubscriptionId}.", subscriptionId);
            return null;
        }
    }
}
