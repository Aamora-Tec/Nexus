namespace Nexus.Domain.Entities;

public enum BusinessOrderStatus
{
    /// <summary>The yearly subscription exists in Asaas and the first charge has not been paid.</summary>
    AwaitingPayment,

    /// <summary>The current year is paid and the license key for it was issued.</summary>
    Paid,

    /// <summary>Paid, but the key could not be signed here (no private key): the Aamora issues it by hand.</summary>
    PaidLicensePending,

    /// <summary>A charge (first or renewal) is overdue. The license, if any, keeps working until it expires.</summary>
    Overdue,

    /// <summary>Refunded or ended by the Aamora. No further charges.</summary>
    Canceled,
}

/// <summary>
/// A Business (self-hosted) sale, charged yearly through Asaas (#96). Created by an instance
/// administrator after the commercial contact; the license key is issued when the webhook
/// confirms the payment. Not tied to a Nexus account: the customer runs their own instance.
/// </summary>
public class BusinessOrder
{
    public const int MaxCompanyLength = 200;
    public const int MaxDocumentLength = 14;
    public const int MaxContactNameLength = 200;
    public const int MaxEmailLength = 256;
    public const int MaxLicenseIdLength = 60;

    public Guid Id { get; set; }

    /// <summary>What the license shows as the customer and what the invoice is issued to.</summary>
    public string Company { get; set; } = "";

    /// <summary>CNPJ (or CPF) of the payer, digits only. Asaas requires it.</summary>
    public string Document { get; set; } = "";

    public string ContactName { get; set; } = "";
    public string ContactEmail { get; set; } = "";

    /// <summary>Active-user cap of the tier bought. Null = unlimited.</summary>
    public int? MaxActiveUsers { get; set; }

    /// <summary>Yearly price of the tier, in BRL, as sold.</summary>
    public decimal AmountBrl { get; set; }

    /// <summary>Due date of the first charge; each paid year starts at a charge's due date.</summary>
    public DateOnly StartsAt { get; set; }

    /// <summary>Goes into the key as <c>licenseId</c>, so the Aamora can find this order from a customer's screen.</summary>
    public string LicenseId { get; set; } = "";

    public BusinessOrderStatus Status { get; set; }

    public string? AsaasCustomerId { get; set; }
    public string? AsaasSubscriptionId { get; set; }

    /// <summary>Invoice page of the charge waiting for payment, for the administrator to copy.</summary>
    public string? InvoiceUrl { get; set; }

    /// <summary>The newest key issued for this order and what it covers.</summary>
    public string? LicenseKey { get; set; }
    public DateTime? LicenseExpiresAtUtc { get; set; }
    public DateTime? LicenseIssuedAtUtc { get; set; }

    public string? PaidPaymentId { get; set; }
    public DateTime? PaidAtUtc { get; set; }

    // Same order guard as WorkspaceSubscription.AsaasEventAtUtc.
    public DateTime? AsaasEventAtUtc { get; set; }

    public string? CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
