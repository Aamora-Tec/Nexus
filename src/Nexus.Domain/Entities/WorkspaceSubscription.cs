namespace Nexus.Domain.Entities;

// One per workspace: the plan is bought for a workspace, not for a user account, so two
// workspaces of the same owner can be on different plans.
public class WorkspaceSubscription
{
    public const int MaxBillingNameLength = 200;
    public const int MaxBillingDocumentLength = 14;

    /// <summary>
    /// How long a workspace keeps the paid plan after a charge is overdue. Pix and boleto have no
    /// automatic retry: the person has to go and pay, so a week leaves room for that.
    /// </summary>
    public static readonly TimeSpan PastDueGrace = TimeSpan.FromDays(7);

    public Guid WorkspaceId { get; set; }
    public Workspace Workspace { get; set; } = null!;

    public WorkspacePlan Plan { get; set; }
    public SubscriptionStatus Status { get; set; }

    // Billed seats (members). Starter is free, but the count is kept anyway so that upgrading
    // starts from the real team size.
    public int Seats { get; set; }

    // Null while the workspace has never paid for a period (Starter).
    public DateTime? CurrentPeriodStartUtc { get; set; }
    public DateTime? CurrentPeriodEndUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    // Who pays, as the payment provider needs it (#96): a name or company name and a CPF/CNPJ
    // (digits only). Given by the Owner before the first subscription; never a card.
    public string? BillingName { get; set; }
    public string? BillingDocument { get; set; }

    // Billing (#96): set once the Owner starts a Pro subscription in Asaas. Null on Starter.
    public string? AsaasCustomerId { get; set; }
    public string? AsaasSubscriptionId { get; set; }

    // The Asaas charge that paid for the current period, so a refund of that charge (and only
    // that one) ends the plan.
    public string? PaidPaymentId { get; set; }

    // When the newest Asaas event applied here was created. Delivery order is not guaranteed, so
    // an older event arriving late must not undo a newer one.
    public DateTime? AsaasEventAtUtc { get; set; }

    public static WorkspaceSubscription StartStarter(Guid workspaceId, DateTime nowUtc) => new()
    {
        WorkspaceId = workspaceId,
        Plan = WorkspacePlan.Starter,
        Status = SubscriptionStatus.Active,
        Seats = 1,
        CreatedAtUtc = nowUtc,
        UpdatedAtUtc = nowUtc
    };

    // The plan whose limits and features apply right now. A canceled paid plan keeps working
    // until the end of the period already paid for, then the workspace falls back to Starter —
    // the same rule the Terms of Use promise. An overdue renewal gets the grace period on top of
    // the paid period; after that the workspace is Starter until a payment confirms.
    public WorkspacePlan EffectivePlan(DateTime nowUtc) => Status switch
    {
        SubscriptionStatus.Canceled when CurrentPeriodEndUtc is not { } end || nowUtc >= end => WorkspacePlan.Starter,
        SubscriptionStatus.PastDue when CurrentPeriodEndUtc is not { } end || nowUtc >= end + PastDueGrace => WorkspacePlan.Starter,
        _ => Plan
    };
}
