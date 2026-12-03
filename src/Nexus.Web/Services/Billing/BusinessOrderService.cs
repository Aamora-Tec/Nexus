using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Licensing;
using Nexus.Web.Services.Licensing;

namespace Nexus.Web.Services.Billing;

/// <summary>What the administrator fills in to sell a Business year (#96).</summary>
/// <param name="TierKey">A <see cref="BusinessTier.Key"/>.</param>
public sealed record BusinessOrderRequest(
    string? Company,
    string? Document,
    string? ContactName,
    string? ContactEmail,
    string? TierKey,
    DateOnly? StartsAt);

public sealed record BusinessOrderResult(BusinessOrder? Order, string? Error);

/// <summary>
/// Business (self-hosted) sales charged through Asaas (#96): an instance administrator creates
/// the order, Asaas invoices the customer yearly, and when the webhook confirms a payment the
/// license key for that year is signed here and e-mailed. The GHCR read token stays manual
/// (docs/canal-business.md): the commercial inbox is told to issue it.
/// </summary>
public class BusinessOrderService(
    IDbContextFactory<AppDbContext> dbFactory,
    IAsaasGateway gateway,
    IOptions<AsaasOptions> asaas,
    Mailer mailer,
    LicenseIssuer issuer,
    IOptions<CommercialOptions> commercial,
    IOptions<SupportOptions> support,
    IConfiguration configuration,
    ILogger<BusinessOrderService> logger,
    TimeProvider? timeProvider = null,
    AuditLogService? audit = null)
{
    private const string DefaultDocsUrl = "https://docs-nexus.aamora.com.br";
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public bool IsEnabled => asaas.Value.IsConfigured;

    /// <summary>Whether a confirmed payment issues the key here, or leaves it to the CLI.</summary>
    public bool IssuesLicenses => issuer.IsConfigured;

    public async Task<IReadOnlyList<BusinessOrder>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.BusinessOrders.AsNoTracking().OrderByDescending(o => o.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Creates the customer and the yearly subscription in Asaas, stores the order and e-mails
    /// the contact the invoice of the first year. Nothing is licensed yet.
    /// </summary>
    public async Task<BusinessOrderResult> CreateAsync(BusinessOrderRequest request, string? actorUserId, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return new BusinessOrderResult(null, "A cobrança pelo Asaas não está configurada nesta instância.");
        }

        var company = request.Company?.Trim();
        if (string.IsNullOrEmpty(company) || company.Length > BusinessOrder.MaxCompanyLength)
        {
            return new BusinessOrderResult(null, "Informe a empresa.");
        }

        var document = BrazilianDocument.Normalize(request.Document);
        if (document is null)
        {
            return new BusinessOrderResult(null, "Informe um CNPJ (ou CPF) válido.");
        }

        var contactName = request.ContactName?.Trim();
        if (string.IsNullOrEmpty(contactName) || contactName.Length > BusinessOrder.MaxContactNameLength)
        {
            return new BusinessOrderResult(null, "Informe o nome do contato.");
        }

        var email = request.ContactEmail?.Trim();
        if (string.IsNullOrEmpty(email) || email.Length > BusinessOrder.MaxEmailLength || !email.Contains('@') || email.Contains(' '))
        {
            return new BusinessOrderResult(null, "Informe o e-mail do contato.");
        }

        var tier = BusinessPricing.Find(request.TierKey);
        if (tier is null)
        {
            return new BusinessOrderResult(null, "Escolha a faixa de usuários ativos.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var today = AsaasDates.Today(clock);
        var startsAt = request.StartsAt ?? today;
        if (startsAt < today)
        {
            return new BusinessOrderResult(null, "A data de início não pode ficar no passado.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var order = new BusinessOrder
        {
            Id = Guid.NewGuid(),
            Company = company,
            Document = document,
            ContactName = contactName,
            ContactEmail = email,
            MaxActiveUsers = tier.MaxActiveUsers,
            AmountBrl = tier.YearlyAmountBrl,
            StartsAt = startsAt,
            LicenseId = await UniqueLicenseIdAsync(db, company, startsAt.Year, cancellationToken),
            Status = BusinessOrderStatus.AwaitingPayment,
            CreatedByUserId = actorUserId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        var reference = $"business:{order.Id}";

        // The row first, the recurring charge second: an Asaas subscription with no order to
        // match it would invoice the customer every year with nobody listening.
        db.BusinessOrders.Add(order);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Identificador de licença {LicenseId} já existe (dois pedidos ao mesmo tempo?).", order.LicenseId);
            return new BusinessOrderResult(null, "Não foi possível gerar o identificador da licença. Tente de novo.");
        }

        try
        {
            order.AsaasCustomerId = await gateway.CreateCustomerAsync(new AsaasCustomerRequest(company, document, email, reference), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            order.AsaasSubscriptionId = await gateway.CreateSubscriptionAsync(new AsaasSubscriptionRequest(
                order.AsaasCustomerId, tier.YearlyAmountBrl, AsaasCycle.Yearly, startsAt,
                $"Nexus Business · {tier.Label} · licença {order.LicenseId}", reference), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao criar o pedido Business de {Company} no Asaas.", company);
            // Nothing recurring exists yet (the subscription is the last call), so the order can go.
            db.BusinessOrders.Remove(order);
            await db.SaveChangesAsync(cancellationToken);
            return new BusinessOrderResult(null, ex is AsaasApiException api ? api.Message : "O Asaas não respondeu. Tente de novo em instantes.");
        }

        try
        {
            order.InvoiceUrl = AsaasPayment.OldestOpen(await gateway.ListPaymentsAsync(order.AsaasSubscriptionId, 5, cancellationToken))?.InvoiceUrl;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao buscar a fatura do pedido Business {OrderId}.", order.Id);
        }

        if (audit is not null)
        {
            await audit.LogAsync(actorUserId, AuditAction.BusinessOrderCreated, order.Id.ToString(), $"{company} · {tier.Label}", cancellationToken);
        }

        await SendInvoiceEmailAsync(order, renewal: false, cancellationToken);
        return new BusinessOrderResult(order, null);
    }

    /// <summary>
    /// Signs the key that covers one year from <paramref name="periodStart"/> and stores it on the
    /// order. False (and nothing stored) when this instance has no private key, or when the key
    /// cannot be signed: the payment still counts, and the key is then issued with the CLI.
    /// </summary>
    public bool TryIssueLicense(BusinessOrder order, DateOnly periodStart)
    {
        if (!issuer.IsConfigured)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var expiresAt = new DateTimeOffset(periodStart.AddYears(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var claims = new LicenseClaims(order.LicenseId, order.Company, LicenseClaims.BusinessPlan, order.MaxActiveUsers,
            now, expiresAt, expiresAt + LicenseClaims.DefaultUpdateGrace);

        try
        {
            order.LicenseKey = issuer.Issue(claims);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            // A wrong License__PrivateKey must not turn a paid order into a failed webhook.
            logger.LogError(ex, "Não foi possível assinar a licença {LicenseId}; emita pela CLI.", order.LicenseId);
            return false;
        }

        order.LicenseIssuedAtUtc = now.UtcDateTime;
        order.LicenseExpiresAtUtc = expiresAt.UtcDateTime;
        return true;
    }

    /// <summary>
    /// After a payment was applied and saved: the key to the customer, the reminder to the Aamora.
    /// <paramref name="periodStart"/> is the paid charge's due date, which the CLI command in the
    /// reminder needs when the key was not signed here.
    /// </summary>
    public async Task NotifyPaidAsync(BusinessOrder order, bool licenseIssued, DateOnly periodStart, CancellationToken cancellationToken = default)
    {
        if (licenseIssued)
        {
            await SendLicenseEmailAsync(order, cancellationToken);
            if (audit is not null)
            {
                await audit.LogAsync(null, AuditAction.BusinessLicenseIssued, order.Id.ToString(),
                    $"{order.LicenseId} até {order.LicenseExpiresAtUtc:dd/MM/yyyy}", cancellationToken);
            }
        }

        await SendCommercialEmailAsync(order,
            subject: $"Pedido Business pago: {order.Company}",
            preview: licenseIssued ? "Chave emitida e enviada; falta o token do registro." : "Pagamento confirmado; emita a chave pela CLI.",
            paragraphs:
            [
                licenseIssued
                    ? $"O Asaas confirmou o pagamento e a chave de licença {order.LicenseId} foi emitida e enviada para {order.ContactEmail}."
                    : $"O Asaas confirmou o pagamento, mas esta instância não tem License__PrivateKey: emita a chave com `nexus-license issue --customer \"{order.Company}\" --license-id {order.LicenseId} --expires {periodStart.AddYears(1):yyyy-MM-dd} {(order.MaxActiveUsers is { } max ? $"--max-users {max}" : "--unlimited")}` e mande para {order.ContactEmail}.",
                "Falta o token de leitura do registro de imagens: gere um token classic com read:packages para este cliente e mande junto (docs/canal-business.md).",
            ], cancellationToken);
    }

    /// <summary>A renewal charge appeared: the contact gets its invoice.</summary>
    public Task NotifyRenewalInvoiceAsync(BusinessOrder order, CancellationToken cancellationToken = default) =>
        SendInvoiceEmailAsync(order, renewal: true, cancellationToken);

    public async Task NotifyRefundedAsync(BusinessOrder order, CancellationToken cancellationToken = default) =>
        await SendCommercialEmailAsync(order,
            subject: $"Pedido Business estornado: {order.Company}",
            preview: "O pagamento foi estornado; o pedido está cancelado.",
            paragraphs: [$"O Asaas estornou o pagamento do pedido {order.LicenseId}. A assinatura anual foi encerrada no Asaas; a licença já emitida continua valendo até vencer; revogue o token do registro se for o caso."],
            cancellationToken);

    private async Task SendInvoiceEmailAsync(BusinessOrder order, bool renewal, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(order.InvoiceUrl))
        {
            return;
        }

        var tier = BusinessPricing.ForCap(order.MaxActiveUsers);
        var content = EmailTemplate.Render(
            title: renewal ? "Renovação do Nexus Business" : "Sua assinatura do Nexus Business",
            preview: $"Fatura de {Money(order.AmountBrl)} para {order.Company}.",
            paragraphs:
            [
                $"Olá, {order.ContactName}. " + (renewal
                    ? $"A assinatura anual do Nexus Business de {order.Company} está vencendo e a fatura do próximo ano já está disponível."
                    : $"A assinatura anual do Nexus Business de {order.Company} foi criada."),
                "Pague pela fatura abaixo, por Pix, boleto ou cartão. Assim que o pagamento for confirmado, a chave de licença chega neste e-mail; o acesso à imagem Docker vem em outro e-mail, da equipe da Aamora.",
            ],
            button: new EmailButton("Pagar a fatura", order.InvoiceUrl),
            details:
            [
                new EmailDetail("Empresa", order.Company),
                new EmailDetail("CNPJ/CPF", BrazilianDocument.Format(order.Document)),
                new EmailDetail("Faixa", tier?.Label ?? "—"),
                new EmailDetail("Valor", Money(order.AmountBrl) + " por ano"),
                new EmailDetail("Identificador da licença", order.LicenseId),
            ],
            footnote: Footnote());

        await TrySendAsync(order.ContactEmail, renewal ? $"Renovação do Nexus Business: {order.Company}" : $"Nexus Business: fatura de {order.Company}", content, cancellationToken);
    }

    private async Task SendLicenseEmailAsync(BusinessOrder order, CancellationToken cancellationToken)
    {
        if (order.LicenseKey is null)
        {
            return;
        }

        var docs = (configuration["Docs:SiteUrl"] is { Length: > 0 } url ? url : DefaultDocsUrl).TrimEnd('/');
        var content = EmailTemplate.Render(
            title: "Sua chave de licença do Nexus Business",
            preview: $"Pagamento confirmado: a licença de {order.Company} está emitida.",
            paragraphs:
            [
                $"Olá, {order.ContactName}. O pagamento foi confirmado. Esta é a chave de licença de {order.Company}, válida até {order.LicenseExpiresAtUtc:dd/MM/yyyy} e com atualizações até {order.LicenseExpiresAtUtc?.Add(LicenseClaims.DefaultUpdateGrace):dd/MM/yyyy}:",
                order.LicenseKey,
                "Cole a chave em Licença da instalação, dentro do Nexus, ou na variável License__Key do container. O token de leitura do registro de imagens, para baixar a imagem, chega em outro e-mail da equipe da Aamora.",
            ],
            button: new EmailButton("Como instalar", $"{docs}/self-hosted/instalacao/"),
            details:
            [
                new EmailDetail("Empresa", order.Company),
                new EmailDetail("Faixa", BusinessPricing.ForCap(order.MaxActiveUsers)?.Label ?? "—"),
                new EmailDetail("Identificador da licença", order.LicenseId),
            ],
            footnote: Footnote());

        await TrySendAsync(order.ContactEmail, $"Nexus Business: chave de licença de {order.Company}", content, cancellationToken);
    }

    private async Task SendCommercialEmailAsync(BusinessOrder order, string subject, string preview, IReadOnlyList<string> paragraphs, CancellationToken cancellationToken)
    {
        var inbox = new[] { commercial.Value.Email, support.Value.Email }
            .Select(e => e?.Trim())
            .FirstOrDefault(e => !string.IsNullOrEmpty(e));
        if (string.IsNullOrEmpty(inbox))
        {
            logger.LogWarning("Pedido Business {OrderId}: sem caixa comercial configurada para avisar.", order.Id);
            return;
        }

        var content = EmailTemplate.Render(subject, preview, paragraphs, details:
        [
            new EmailDetail("Empresa", order.Company),
            new EmailDetail("CNPJ/CPF", BrazilianDocument.Format(order.Document)),
            new EmailDetail("Contato", $"{order.ContactName} <{order.ContactEmail}>"),
            new EmailDetail("Faixa", BusinessPricing.ForCap(order.MaxActiveUsers)?.Label ?? "—"),
            new EmailDetail("Valor", Money(order.AmountBrl) + " por ano"),
            new EmailDetail("Licença", order.LicenseId),
        ]);

        await TrySendAsync(inbox, subject, content, cancellationToken);
    }

    private async Task TrySendAsync(string to, string subject, EmailContent content, CancellationToken cancellationToken)
    {
        try
        {
            if (!await mailer.SendAsync(to, subject, content.Html, content.Text))
            {
                logger.LogWarning("E-mail \"{Subject}\" para {To} não foi entregue.", subject, to);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Falha ao enviar \"{Subject}\" para {To}.", subject, to);
        }
    }

    private string? Footnote()
    {
        var email = commercial.Value.Email ?? support.Value.Email;
        return string.IsNullOrWhiteSpace(email) ? null : $"Dúvidas sobre a assinatura: {email}.";
    }

    private static string Money(decimal amount) => amount.ToString("C", PtBr);

    // "ACME-2027", from the company name, as the CLI's examples do; a second order of the same
    // company in the same year gets "-2", "-3"…
    private static async Task<string> UniqueLicenseIdAsync(AppDbContext db, string company, int year, CancellationToken cancellationToken)
    {
        var slug = new StringBuilder();
        foreach (var ch in company.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                slug.Append(char.ToUpperInvariant(ch));
            }
            if (slug.Length == 12)
            {
                break;
            }
        }
        var root = $"{(slug.Length == 0 ? "CLIENTE" : slug.ToString())}-{year}";

        var candidate = root;
        for (var n = 2; await db.BusinessOrders.AnyAsync(o => o.LicenseId == candidate, cancellationToken); n++)
        {
            candidate = $"{root}-{n}";
        }
        return candidate;
    }
}
