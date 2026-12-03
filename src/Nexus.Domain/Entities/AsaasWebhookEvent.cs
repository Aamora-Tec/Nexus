namespace Nexus.Domain.Entities;

// One row per Asaas webhook event already applied (#96). Asaas delivers each event at least
// once; the id makes a redelivery a no-op. Purged after 90 days by DataRetentionHostedService.
public class AsaasWebhookEvent
{
    /// <summary>Asaas's own event id (<c>evt_…</c>).</summary>
    public string Id { get; set; } = "";

    /// <summary>The event name, e.g. <c>PAYMENT_CONFIRMED</c>. For the logs, not for logic.</summary>
    public string Type { get; set; } = "";

    public DateTime ProcessedAtUtc { get; set; }
}
