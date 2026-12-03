using System.Globalization;

namespace Nexus.Web.Services.Billing;

/// <summary>One tier of the Business plan: a cap of active users and its yearly price.</summary>
/// <param name="MaxActiveUsers">Null = unlimited.</param>
public sealed record BusinessTier(int? MaxActiveUsers, decimal YearlyAmountBrl)
{
    /// <summary>Stable value for forms and configuration (<c>25</c>, <c>50</c>… or <c>ilimitado</c>).</summary>
    public string Key => MaxActiveUsers?.ToString(CultureInfo.InvariantCulture) ?? "ilimitado";

    public string Label => MaxActiveUsers is { } max ? $"Até {max} usuários ativos" : "Usuários ativos ilimitados";

    public string Price => YearlyAmountBrl.ToString("C0", CultureInfo.GetCultureInfo("pt-BR")) + "/ano";
}

/// <summary>
/// The Business price list (approved 18/11/2026), the same one the landing and
/// <c>docs-site/docs/guia/planos.md</c> show. Change the three together.
/// </summary>
public static class BusinessPricing
{
    public static readonly IReadOnlyList<BusinessTier> Tiers =
    [
        new(25, 5900m),
        new(50, 9900m),
        new(100, 16900m),
        new(250, 34900m),
        new(null, 59900m),
    ];

    public static BusinessTier? Find(string? key) =>
        Tiers.FirstOrDefault(t => string.Equals(t.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static BusinessTier? ForCap(int? maxActiveUsers) =>
        Tiers.FirstOrDefault(t => t.MaxActiveUsers == maxActiveUsers);
}
