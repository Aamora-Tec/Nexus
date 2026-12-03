using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Web.Components.Pages;

namespace Nexus.Web.Tests;

/// <summary>
/// Cobre os textos de planos da landing (#51).
/// </summary>
/// <remarks>
/// A página pública é a primeira promessa que o visitante lê. Com limites (#52/#53), cobrança
/// pelo Asaas (#96) e login pelo Active Directory no ar, ela não pode mais falar em lançamento
/// nem marcar os planos pagos como "em breve" (#98).
/// </remarks>
public class LandingPricingTests
{
    [Theory]
    [InlineData("Planilhas colaborativas")]
    [InlineData("cancele quando quiser")]
    [InlineData("Começar com o Pro")]
    [InlineData("Plano gratuito para até 5 pessoas")]
    public async Task Landing_DoesNotPromiseWhatTheProductLacks(string promise)
    {
        var html = await RenderLandingAsync();

        Assert.DoesNotContain(promise, html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Landing_SaysThePaidPlansAreLive()
    {
        var html = await RenderLandingAsync();

        Assert.Contains("Comece de graça no Starter", html);
        Assert.Contains("cobrados pelo Asaas", html);
        Assert.DoesNotContain("grátis e sem limites", html);
        Assert.DoesNotContain("ainda não está ativa", html);
    }

    [Fact]
    public async Task PaidPlans_HaveNoComingSoonFlags()
    {
        var html = await RenderLandingAsync();

        Assert.DoesNotContain("em breve", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pricing-soon", html);
        Assert.Equal(0, Regex.Matches(html, """<span class="pricing-flag">Em breve</span>""").Count);
        Assert.Contains("""<span class="pricing-flag">Mais escolhido</span>""", html);
    }

    /// <summary>
    /// O botão do Business não pode levar para "Criar conta grátis": quem procura contrato e nota
    /// fiscal não está pedindo uma conta. Ele leva para o formulário de contato comercial (#56).
    /// </summary>
    [Fact]
    public async Task BusinessCard_OpensThePricingDialog_WhichLinksToTheCommercialContactForm()
    {
        var html = await RenderLandingAsync();
        var business = html[html.IndexOf("<h3>Business</h3>", StringComparison.Ordinal)..];
        business = business[..business.IndexOf("</div>", StringComparison.Ordinal)];
        var dialog = html[html.IndexOf("id=\"business-pricing\"", StringComparison.Ordinal)..];
        dialog = dialog[..dialog.IndexOf("</dialog>", StringComparison.Ordinal)];

        // O card não manda para o cadastro: "Saiba mais" abre a janela de faixas (#85), e é lá
        // que fica o caminho para o contato comercial.
        Assert.DoesNotContain("Account/Register", business);
        Assert.Contains("data-nexus-target=\"business-pricing\"", business);
        Assert.Contains("href=\"contato-comercial\"", dialog);
        Assert.Contains("R$ 5.900", dialog);
        Assert.Contains("R$ 59.900", dialog);
    }

    [Fact]
    public async Task Comparison_ListsTheThreePlans_WithSelfHostedOnlyInBusiness()
    {
        var html = await RenderLandingAsync();
        var row = html[html.IndexOf("Instalação na sua rede", StringComparison.Ordinal)..];
        row = row[..row.IndexOf("</tr>", StringComparison.Ordinal)];

        Assert.Contains("pricing-compare-table", html);
        // O renderizador codifica os acentos dos rótulos; as classes do ícone não mudam.
        Assert.Equal(2, CountOf(row, "is-no"));
        Assert.Equal(1, CountOf(row, "is-yes"));
    }

    private static int CountOf(string text, string needle)
    {
        var count = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static async Task<string> RenderLandingAsync()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Landing>()).ToHtmlString());
    }
}
