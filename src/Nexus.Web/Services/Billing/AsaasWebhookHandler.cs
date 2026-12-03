using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;

namespace Nexus.Web.Services.Billing;

public enum AsaasWebhookOutcome
{
    Processed,

    /// <summary>Already applied before: Asaas delivers each event at least once.</summary>
    Duplicate,

    /// <summary>Valid, but not something billing reacts to, or about a charge that is not ours.</summary>
    Ignored,

    /// <summary>The <c>asaas-access-token</c> header does not match: not from our webhook. Nothing changes.</summary>
    InvalidToken,

    /// <summary>Billing is off (<see cref="AsaasOptions.IsConfigured"/>).</summary>
    NotConfigured,
}

/// <summary>
/// Applies Asaas's word on a charge to the workspace (Pro) or the Business order it pays for
/// (#96). This is the only path that turns a workspace Pro, renews it, marks it past due after
/// an overdue charge, or issues a Business license.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Every call is checked against the webhook token before anything is read.</item>
/// <item>Idempotent: the event id is stored with the change, in the same save, so a redelivery is a no-op.</item>
/// <item>Order-safe: an event older than the last one applied to the same subscription does not overwrite it.</item>
/// <item>The Asaas account has other webhooks (other systems): a charge whose subscription is not
/// in our tables is ignored, with 200, so their queue is never held up by us.</item>
/// </list>
/// </remarks>
public class AsaasWebhookHandler(
    IDbContextFactory<AppDbContext> dbFactory,
    IOptions<AsaasOptions> options,
    IAsaasGateway gateway,
    BusinessOrderService businessOrders,
    ILogger<AsaasWebhookHandler> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<AsaasWebhookOutcome> HandleAsync(string payload, string? token, CancellationToken cancellationToken = default)
    {
        if (!options.Value.IsConfigured)
        {
            return AsaasWebhookOutcome.NotConfigured;
        }

        if (!TokenMatches(token))
        {
            logger.LogWarning("Webhook do Asaas recusado: token inválido.");
            return AsaasWebhookOutcome.InvalidToken;
        }

        if (!TryParse(payload, out var webhookEvent))
        {
            // Not something we can read: 200 anyway, or Asaas retries it fifteen times and then
            // pauses the whole queue behind it.
            logger.LogWarning("Webhook do Asaas ignorado: corpo que não é um evento.");
            return AsaasWebhookOutcome.Ignored;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.AsaasWebhookEvents.AnyAsync(e => e.Id == webhookEvent.Id, cancellationToken))
        {
            return AsaasWebhookOutcome.Duplicate;
        }

        var afterSave = new List<Func<CancellationToken, Task>>();
        var applied = false;
        if (webhookEvent.Payment is { SubscriptionId: { } subscriptionId } payment && webhookEvent.Name.StartsWith("PAYMENT_", StringComparison.Ordinal))
        {
            var outcome = await ApplyPaymentAsync(db, subscriptionId, webhookEvent.Name, payment, webhookEvent.CreatedAtUtc, afterSave, cancellationToken);
            if (outcome is null)
            {
                // Not ours — or ours, but delivered before the row with the subscription id was
                // saved (Asaas fires PAYMENT_CREATED while the create call is still in flight). Not
                // recorded, so a redelivery is looked at again once the row exists.
                return AsaasWebhookOutcome.Ignored;
            }
            applied = outcome.Value;
        }

        db.AsaasWebhookEvents.Add(new AsaasWebhookEvent
        {
            Id = webhookEvent.Id,
            Type = webhookEvent.Name,
            ProcessedAtUtc = clock.GetUtcNow().UtcDateTime,
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The same event delivered twice at once: the other delivery won and applied it.
            if (await IsRecordedAsync(webhookEvent.Id, cancellationToken))
            {
                return AsaasWebhookOutcome.Duplicate;
            }
            throw;
        }

        // E-mails only after the change is safely stored; a failed e-mail never undoes a payment.
        foreach (var action in afterSave)
        {
            await action(cancellationToken);
        }

        return applied ? AsaasWebhookOutcome.Processed : AsaasWebhookOutcome.Ignored;
    }

    /// <returns>True applied, false ignored, null when the subscription is not in our tables.</returns>
    private async Task<bool?> ApplyPaymentAsync(AppDbContext db, string subscriptionId, string eventName, PaymentEvent payment, DateTime at,
        List<Func<CancellationToken, Task>> afterSave, CancellationToken cancellationToken)
    {
        var subscription = await db.WorkspaceSubscriptions.FirstOrDefaultAsync(s => s.AsaasSubscriptionId == subscriptionId, cancellationToken);
        if (subscription is not null)
        {
            return ApplyToWorkspace(subscription, eventName, payment, at, afterSave);
        }

        var order = await db.BusinessOrders.FirstOrDefaultAsync(o => o.AsaasSubscriptionId == subscriptionId, cancellationToken);
        if (order is not null)
        {
            return ApplyToBusinessOrder(order, eventName, payment, at, afterSave);
        }

        logger.LogInformation("Evento {Event} do Asaas sobre a assinatura {SubscriptionId}, que não é do Nexus.", eventName, subscriptionId);
        return null;
    }

    // The money went back, so the recurrence must stop too: otherwise Asaas keeps invoicing.
    // Best effort, after the save; a failure is logged and the next refund or a person fixes it.
    private Func<CancellationToken, Task> EndSubscriptionInAsaas(string subscriptionId) => async ct =>
    {
        try
        {
            await gateway.DeleteSubscriptionAsync(subscriptionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao encerrar a assinatura {SubscriptionId} no Asaas depois do estorno.", subscriptionId);
        }
    };

    private bool ApplyToWorkspace(WorkspaceSubscription subscription, string eventName, PaymentEvent payment, DateTime at, List<Func<CancellationToken, Task>> afterSave)
    {
        if (subscription.AsaasEventAtUtc is { } last && last > at)
        {
            return false; // a newer event already applied wins
        }

        var now = clock.GetUtcNow().UtcDateTime;
        switch (eventName)
        {
            case "PAYMENT_CONFIRMED":
            case "PAYMENT_RECEIVED":
                // A charge pays for the month that starts on its due date.
                var start = payment.DueDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                var end = start.AddMonths(1);
                if (subscription.CurrentPeriodEndUtc is not { } currentEnd || end > currentEnd)
                {
                    subscription.CurrentPeriodStartUtc = start;
                    subscription.CurrentPeriodEndUtc = end;
                }
                subscription.PaidPaymentId = payment.Id;
                subscription.Plan = WorkspacePlan.Pro;
                if (subscription.Status != SubscriptionStatus.Canceled)
                {
                    // Canceled by the owner, then a charge issued before that got paid: the period
                    // extends, the cancellation stands.
                    subscription.Status = SubscriptionStatus.Active;
                }
                break;

            case "PAYMENT_OVERDUE":
                if (subscription.Plan != WorkspacePlan.Pro || subscription.Status != SubscriptionStatus.Active)
                {
                    return false; // first charge never paid, or already canceled: nothing to downgrade
                }
                subscription.Status = SubscriptionStatus.PastDue;
                break;

            case "PAYMENT_REFUNDED":
            case "PAYMENT_CHARGEBACK_REQUESTED":
                if (payment.Id != subscription.PaidPaymentId)
                {
                    return false;
                }
                // The money for the current period went back: the period ends now.
                subscription.Status = SubscriptionStatus.Canceled;
                subscription.CurrentPeriodEndUtc = now;
                afterSave.Add(EndSubscriptionInAsaas(subscription.AsaasSubscriptionId!));
                break;

            default:
                return false;
        }

        subscription.AsaasEventAtUtc = at;
        subscription.UpdatedAtUtc = now;
        return true;
    }

    private bool ApplyToBusinessOrder(BusinessOrder order, string eventName, PaymentEvent payment, DateTime at, List<Func<CancellationToken, Task>> afterSave)
    {
        if (order.AsaasEventAtUtc is { } last && last > at)
        {
            return false;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        switch (eventName)
        {
            case "PAYMENT_CREATED":
                // The charge of the next year appeared (Asaas generates it ahead of the due
                // date): keep its invoice and send it to the contact.
                if (payment.InvoiceUrl is null || payment.Id == order.PaidPaymentId)
                {
                    return false;
                }
                order.InvoiceUrl = payment.InvoiceUrl;
                if (order.PaidPaymentId is not null && order.Status != BusinessOrderStatus.Canceled)
                {
                    afterSave.Add(ct => businessOrders.NotifyRenewalInvoiceAsync(order, ct));
                }
                break;

            case "PAYMENT_CONFIRMED":
            case "PAYMENT_RECEIVED":
                if (payment.Id == order.PaidPaymentId && order.Status is BusinessOrderStatus.Paid or BusinessOrderStatus.PaidLicensePending)
                {
                    return false; // CONFIRMED then RECEIVED for the same charge: the first one did the work
                }
                order.PaidPaymentId = payment.Id;
                order.PaidAtUtc = now;
                var issued = businessOrders.TryIssueLicense(order, payment.DueDate);
                order.Status = issued ? BusinessOrderStatus.Paid : BusinessOrderStatus.PaidLicensePending;
                afterSave.Add(ct => businessOrders.NotifyPaidAsync(order, issued, payment.DueDate, ct));
                break;

            case "PAYMENT_OVERDUE":
                if (order.Status == BusinessOrderStatus.Canceled)
                {
                    return false;
                }
                order.Status = BusinessOrderStatus.Overdue;
                break;

            case "PAYMENT_REFUNDED":
            case "PAYMENT_CHARGEBACK_REQUESTED":
                if (payment.Id != order.PaidPaymentId)
                {
                    return false;
                }
                order.Status = BusinessOrderStatus.Canceled;
                afterSave.Add(EndSubscriptionInAsaas(order.AsaasSubscriptionId!));
                afterSave.Add(ct => businessOrders.NotifyRefundedAsync(order, ct));
                break;

            default:
                return false;
        }

        order.AsaasEventAtUtc = at;
        order.UpdatedAtUtc = now;
        return true;
    }

    private bool TokenMatches(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var expected = Encoding.UTF8.GetBytes(options.Value.WebhookToken!.Trim());
        var given = Encoding.UTF8.GetBytes(token.Trim());
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    private async Task<bool> IsRecordedAsync(string eventId, CancellationToken cancellationToken)
    {
        await using var check = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await check.AsaasWebhookEvents.AnyAsync(e => e.Id == eventId, cancellationToken);
    }

    /// <summary>The fields of an Asaas webhook call that billing reads.</summary>
    internal sealed record WebhookEvent(string Id, string Name, DateTime CreatedAtUtc, PaymentEvent? Payment);

    internal sealed record PaymentEvent(string Id, string? SubscriptionId, string? Status, DateOnly DueDate, DateOnly? PaymentDate, decimal Value, string? InvoiceUrl);

    private bool TryParse(string payload, out WebhookEvent webhookEvent)
    {
        webhookEvent = null!;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var id = GetString(root, "id");
            var name = GetString(root, "event");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name))
            {
                return false;
            }

            PaymentEvent? payment = null;
            if (root.TryGetProperty("payment", out var p) && p.ValueKind == JsonValueKind.Object && GetString(p, "id") is { Length: > 0 } paymentId)
            {
                payment = new PaymentEvent(
                    paymentId,
                    GetString(p, "subscription"),
                    GetString(p, "status"),
                    AsaasDates.Parse(GetString(p, "dueDate")) ?? AsaasDates.Today(clock),
                    AsaasDates.Parse(GetString(p, "paymentDate") ?? GetString(p, "clientPaymentDate")),
                    p.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m,
                    GetString(p, "invoiceUrl"));
            }

            webhookEvent = new WebhookEvent(id, name, AsaasDates.ParseTimestamp(GetString(root, "dateCreated")) ?? clock.GetUtcNow().UtcDateTime, payment);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
