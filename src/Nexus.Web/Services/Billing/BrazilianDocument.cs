namespace Nexus.Web.Services.Billing;

/// <summary>
/// CPF and CNPJ as the payment provider wants them: digits only, check digits right. Validated
/// here so that a typo is caught before a customer is created in Asaas with it.
/// </summary>
public static class BrazilianDocument
{
    /// <summary>The digits of a valid CPF (11) or CNPJ (14), or null when the text is neither.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        return digits.Length switch
        {
            11 when IsValidCpf(digits) => digits,
            14 when IsValidCnpj(digits) => digits,
            _ => null,
        };
    }

    /// <summary><c>000.000.000-00</c> or <c>00.000.000/0000-00</c>, for the screens and e-mails.</summary>
    public static string Format(string? digits) => digits?.Length switch
    {
        11 => $"{digits[..3]}.{digits[3..6]}.{digits[6..9]}-{digits[9..]}",
        14 => $"{digits[..2]}.{digits[2..5]}.{digits[5..8]}/{digits[8..12]}-{digits[12..]}",
        _ => digits ?? "",
    };

    private static bool IsValidCpf(string d)
    {
        if (d.Distinct().Count() == 1)
        {
            return false; // 111.111.111-11 and friends pass the arithmetic but are not CPFs
        }

        return d[9] - '0' == CheckDigit(d, 9, i => 10 - i) && d[10] - '0' == CheckDigit(d, 10, i => 11 - i);
    }

    private static bool IsValidCnpj(string d)
    {
        if (d.Distinct().Count() == 1)
        {
            return false;
        }

        int[] first = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] second = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        return d[12] - '0' == CheckDigit(d, 12, i => first[i]) && d[13] - '0' == CheckDigit(d, 13, i => second[i]);
    }

    private static int CheckDigit(string digits, int length, Func<int, int> weight)
    {
        var sum = 0;
        for (var i = 0; i < length; i++)
        {
            sum += (digits[i] - '0') * weight(i);
        }

        var remainder = sum % 11;
        return remainder < 2 ? 0 : 11 - remainder;
    }
}
