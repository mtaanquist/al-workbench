using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ALDevToolbox.Services.Gateways;

/// <summary>
/// Reads the expiry date from an uploaded licence file, when the file shows it as text.
/// Microsoft doesn't document what is inside a <c>.bclicense</c>, and an <c>.flf</c> is
/// binary, so this is best effort: it looks for the labelled lines the licence
/// information printout uses (through <see cref="GatewayLicenceParser"/>) and for an XML
/// element or attribute whose name contains "Expir". Anything else reads as unknown and
/// the Admin types the date instead.
/// </summary>
public static partial class TestLicenceExpiry
{
    private const int MaxChars = 1024 * 1024;

    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffffffZ", "dd-MM-yyyy", "dd.MM.yyyy", "dd/MM/yyyy", "MM/dd/yyyy"];

    /// <summary>The expiry date the file shows, or null when it shows none this can read.</summary>
    public static DateOnly? TryRead(byte[] content)
    {
        if (content.Length == 0 || content.Length > MaxChars) return null;
        var text = Encoding.UTF8.GetString(content);
        // A binary file decodes to replacement characters and control bytes; don't hunt in it.
        var unreadable = text.Count(c => c == '\uFFFD' || (char.IsControl(c) && c is not '\r' and not '\n' and not '\t'));
        if (unreadable > text.Length / 10) return null;

        if (GatewayLicenceParser.Parse(text).ExpiresOn is { } labelled) return labelled;

        try
        {
            foreach (Match m in XmlExpiry().Matches(text))
            {
                var raw = m.Groups["value"].Value.Trim();
                if (DateTime.TryParseExact(raw, DateFormats, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return DateOnly.FromDateTime(parsed);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        return null;
    }

    // <ExpirationDate>2027-03-31</ExpirationDate>, or ExpirationDate="2027-03-31".
    [GeneratedRegex(@"<(?<name>[\w:.-]*Expir[\w:.-]*)[^>]{0,200}>\s{0,20}(?<value>[0-9][0-9:./TZ-]{7,40})\s{0,20}</|[\w:.-]*Expir[\w:.-]*\s{0,5}=\s{0,5}[""'](?<value>[0-9][0-9:./TZ-]{7,40})[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex XmlExpiry();
}
