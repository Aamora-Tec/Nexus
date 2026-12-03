using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Nexus.Web.Services.Billing;

/// <summary>
/// Bound from the "Asaas" configuration section. Billing stays off — no subscribe button, the
/// webhook answers 404 — until the key and the webhook token are set. Secrets come from the
/// environment (Asaas__ApiKey, Asaas__WebhookToken), never from a file in the repository.
/// </summary>
public sealed class AsaasOptions
{
    public const string ProductionBaseUrl = "https://api.asaas.com/v3";
    public const string SandboxBaseUrl = "https://api-sandbox.asaas.com/v3";

    /// <summary>API key of the Asaas account (production or sandbox: each has its own).</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The token Asaas sends back in the <c>asaas-access-token</c> header of every webhook call,
    /// set when the webhook is created in the Asaas panel. Nothing without it is trusted.
    /// </summary>
    public string? WebhookToken { get; set; }

    /// <summary>Production by default; point at <see cref="SandboxBaseUrl"/> to test.</summary>
    public string BaseUrl { get; set; } = ProductionBaseUrl;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(WebhookToken);
}

public enum AsaasCycle
{
    Monthly,
    Yearly,
}

/// <param name="CpfCnpj">Digits only. Asaas refuses a customer without one.</param>
/// <param name="ExternalReference">What this customer is here (<c>workspace:{id}</c>, <c>business:{id}</c>), for the Asaas panel.</param>
public sealed record AsaasCustomerRequest(string Name, string CpfCnpj, string? Email, string ExternalReference);

/// <param name="NextDueDate">Due date of the first charge.</param>
/// <param name="ExternalReference">Same convention as the customer's: tells our charges apart from any other system on the account.</param>
public sealed record AsaasSubscriptionRequest(
    string CustomerId,
    decimal Value,
    AsaasCycle Cycle,
    DateOnly NextDueDate,
    string Description,
    string ExternalReference);

/// <summary>One charge of a subscription, as "Plano e cobrança" lists it and the webhook reports it.</summary>
/// <param name="Status">Asaas's status: <c>PENDING</c>, <c>CONFIRMED</c>, <c>RECEIVED</c>, <c>OVERDUE</c>, <c>REFUNDED</c>…</param>
/// <param name="InvoiceUrl">Asaas's hosted invoice page, where the person picks Pix, boleto or card and pays.</param>
public sealed record AsaasPayment(
    string Id,
    DateOnly DueDate,
    decimal Value,
    string Status,
    string? InvoiceUrl,
    DateOnly? PaymentDate,
    string? InvoiceNumber)
{
    public bool IsPaid => Status is "CONFIRMED" or "RECEIVED" or "RECEIVED_IN_CASH";
    public bool IsOpen => Status is "PENDING" or "OVERDUE";

    /// <summary>The charge waiting to be paid, oldest due date first: the one to send the person to.</summary>
    public static AsaasPayment? OldestOpen(IEnumerable<AsaasPayment> payments) =>
        payments.Where(p => p.IsOpen).OrderBy(p => p.DueDate).FirstOrDefault();
}

/// <summary>Dates as Asaas writes them: <c>yyyy-MM-dd</c>, and timestamps in Brasília time with no offset.</summary>
public static class AsaasDates
{
    public static readonly TimeZoneInfo Brasilia = FindBrasilia();

    public static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateOnly? Parse(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Today in Brasília: what Asaas compares due dates against.</summary>
    public static DateOnly Today(TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, Brasilia));

    /// <summary>"2024-06-12 16:45:03", Brasília time, to UTC.</summary>
    public static DateTime? ParseTimestamp(string? text)
    {
        if (!DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Brasilia);
    }

    private static TimeZoneInfo FindBrasilia()
    {
        foreach (var id in new[] { "America/Sao_Paulo", "E. South America Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        // No zone database at hand: Brasília has had no daylight saving since 2019.
        return TimeZoneInfo.CreateCustomTimeZone("Brasilia", TimeSpan.FromHours(-3), "Brasília", "Brasília");
    }
}

/// <summary>The calls Nexus makes to Asaas. Faked in tests: nothing here is reachable offline.</summary>
public interface IAsaasGateway
{
    /// <summary>Creates a customer and returns its id (<c>cus_…</c>).</summary>
    Task<string> CreateCustomerAsync(AsaasCustomerRequest request, CancellationToken cancellationToken = default);

    /// <summary>Creates a subscription and returns its id (<c>sub_…</c>). Asaas generates the first charge right away.</summary>
    Task<string> CreateSubscriptionAsync(AsaasSubscriptionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes what the next charges cost, including the charge already generated and still
    /// unpaid. Asaas has no proration: a charge already paid is not touched.
    /// </summary>
    Task UpdateSubscriptionValueAsync(string subscriptionId, decimal value, CancellationToken cancellationToken = default);

    /// <summary>Ends the subscription. Asaas drops its pending charges and keeps the paid ones.</summary>
    Task DeleteSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The charges already generated for a subscription, newest due date first, at most
    /// <paramref name="limit"/> of them. Reads the whole list (up to Asaas's page of 100) before
    /// cutting, so the open charge is never left out by the page order.
    /// </summary>
    Task<IReadOnlyList<AsaasPayment>> ListPaymentsAsync(string subscriptionId, int limit, CancellationToken cancellationToken = default);
}

/// <summary>Asaas answered with an error (4xx/5xx). The message is what Asaas said, when it said anything.</summary>
public sealed class AsaasApiException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class AsaasGateway(IHttpClientFactory httpClientFactory, IOptions<AsaasOptions> options) : IAsaasGateway
{
    public const string HttpClientName = "asaas";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private HttpClient Client()
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        client.BaseAddress = new Uri(options.Value.BaseUrl.TrimEnd('/') + "/");
        client.DefaultRequestHeaders.Remove("access_token");
        client.DefaultRequestHeaders.Add("access_token", options.Value.ApiKey);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nexus-Billing/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<string> CreateCustomerAsync(AsaasCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            name = request.Name,
            cpfCnpj = request.CpfCnpj,
            email = request.Email,
            externalReference = request.ExternalReference,
            // Asaas would otherwise e-mail and text the customer about every charge on its own;
            // the Nexus sends the invoice link itself, with its own words.
            notificationDisabled = true,
        };
        var created = await SendAsync<IdResponse>(HttpMethod.Post, "customers", body, cancellationToken);
        return created.Id;
    }

    public async Task<string> CreateSubscriptionAsync(AsaasSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            customer = request.CustomerId,
            // The person picks Pix, boleto or card on the invoice page; the Nexus never sees a card.
            billingType = "UNDEFINED",
            value = request.Value,
            nextDueDate = AsaasDates.Format(request.NextDueDate),
            cycle = request.Cycle == AsaasCycle.Yearly ? "YEARLY" : "MONTHLY",
            description = request.Description,
            externalReference = request.ExternalReference,
        };
        var created = await SendAsync<IdResponse>(HttpMethod.Post, "subscriptions", body, cancellationToken);
        return created.Id;
    }

    public Task UpdateSubscriptionValueAsync(string subscriptionId, decimal value, CancellationToken cancellationToken = default) =>
        SendAsync<IdResponse>(HttpMethod.Put, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}",
            new { value, updatePendingPayments = true }, cancellationToken);

    public Task DeleteSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) =>
        SendAsync<DeletedResponse>(HttpMethod.Delete, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}", null, cancellationToken);

    public async Task<IReadOnlyList<AsaasPayment>> ListPaymentsAsync(string subscriptionId, int limit, CancellationToken cancellationToken = default)
    {
        var page = await SendAsync<ListResponse<PaymentResponse>>(HttpMethod.Get,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/payments?limit=100", null, cancellationToken);

        return page.Data
            .Where(p => !p.Deleted)
            .Select(p => new AsaasPayment(p.Id, AsaasDates.Parse(p.DueDate) ?? DateOnly.MinValue, p.Value, p.Status ?? "", p.InvoiceUrl,
                AsaasDates.Parse(p.PaymentDate ?? p.ClientPaymentDate), p.InvoiceNumber))
            .OrderByDescending(p => p.DueDate)
            .Take(Math.Max(1, limit))
            .ToList();
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await Client().SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new AsaasApiException(await ReadErrorAsync(response, cancellationToken), (int)response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
            ?? throw new AsaasApiException("Resposta vazia do Asaas.", (int)response.StatusCode);
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var errors = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, cancellationToken);
            var first = errors?.Errors?.FirstOrDefault();
            if (first?.Description is { Length: > 0 } description)
            {
                return $"Asaas: {description}";
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway page, an empty body): the status is all there is to say.
        }

        return $"Asaas respondeu {(int)response.StatusCode}.";
    }

    private sealed record IdResponse(string Id);

    private sealed record DeletedResponse(bool Deleted, string Id);

    private sealed record ListResponse<T>(List<T> Data);

    private sealed record PaymentResponse(
        string Id,
        string? Status,
        decimal Value,
        string? DueDate,
        string? PaymentDate,
        string? ClientPaymentDate,
        string? InvoiceUrl,
        string? InvoiceNumber,
        bool Deleted);

    private sealed record ErrorResponse(List<ErrorItem>? Errors);

    private sealed record ErrorItem(string? Code, string? Description);
}
