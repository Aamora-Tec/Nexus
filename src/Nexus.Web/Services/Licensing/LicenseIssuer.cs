using Microsoft.Extensions.Options;
using Nexus.Licensing;

namespace Nexus.Web.Services.Licensing;

/// <summary>
/// Signs Business license keys on the Aamora's cloud instance when Asaas confirms a payment
/// (#96). Needs <see cref="LicenseOptions.PrivateKey"/>; without it, orders are marked "paid,
/// license pending" and the key is issued with the <c>nexus-license</c> CLI, as before.
/// </summary>
public sealed class LicenseIssuer(IOptions<LicenseOptions> options)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.PrivateKey);

    /// <summary>
    /// The signed key for these claims. Verified against the embedded public key before it is
    /// returned: a private key that is not the Aamora's pair would produce keys no installation
    /// accepts, and that is worth failing loudly over.
    /// </summary>
    public string Issue(LicenseClaims claims)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("License__PrivateKey não está configurada.");
        }

        var key = LicenseKeyCodec.Encode(claims, options.Value.PrivateKey!.Trim());
        if (!LicenseKeyCodec.TryDecode(key, options.Value.PublicKey, out _, out var error))
        {
            throw new InvalidOperationException($"A chave emitida não verifica com a chave pública da instalação: License__PrivateKey não é o par de LicenseOptions.PublicKey ({error}).");
        }

        return key;
    }
}
