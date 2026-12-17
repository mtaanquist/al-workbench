using System.Text.RegularExpressions;

namespace ALWorkbench.Gateway.Contracts;

/// <summary>
/// Which Business Central server settings hold a secret. The gateway withholds their values
/// before they leave the customer's server, and AL Workbench checks again on arrival, so a
/// gateway of an older version (or one changed by hand) still never puts a password in front
/// of the people who can see the solution. In the contract because both sides apply it.
/// </summary>
public static class GatewayServerSettingSecrets
{
    /// <summary>
    /// A setting whose value is a secret. Judged by the words of its key, which Business
    /// Central spells in PascalCase (<c>ApplicationInsightsConnectionString</c>,
    /// <c>AzureKeyVaultClientSecret</c>, <c>ProtectedDatabasePassword</c>), so a setting a later
    /// version adds follows the same words; and, for a key that looks harmless, by a value that
    /// carries a credential the way a connection string or a signed URL does. Whole words, so
    /// <c>ClientServicesCredentialType</c> and <c>ExtendedSecurityTokenLifetime</c> stay
    /// readable. A thumbprint names a certificate and is not a secret. Errs towards hiding.
    /// </summary>
    public static bool IsSecret(string key, string? value = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var words = Words(key);
        if (words.Length == 0) return false;
        static bool Is(string word, params string[] names) => names.Any(n => string.Equals(word, n, StringComparison.OrdinalIgnoreCase));

        // Anywhere in the key: these words only ever name a secret.
        if (words.Any(w => Is(w, "Password", "Passwords", "Pwd", "Passphrase", "Sas"))) return true;
        // Business Central's prefix for what it stores encrypted.
        if (Is(words[0], "Protected")) return true;
        for (var i = 0; i + 1 < words.Length; i++)
        {
            if (Is(words[i], "Connection") && Is(words[i + 1], "String", "Strings")) return true;
            if (Is(words[i], "Private", "Access", "Account", "Shared", "Encryption") && Is(words[i + 1], "Key", "Keys")) return true;
        }
        // At the end (or before "Value"): "ClientSecret", "InstrumentationKey", "AuthToken".
        var last = Is(words[^1], "Value", "Values") && words.Length > 1 ? words[^2] : words[^1];
        if (Is(last, "Secret", "Secrets", "Key", "Keys", "Token", "Tokens", "Credential", "Credentials", "Signature")) return true;

        return value is not null && SecretInValue.IsMatch(value);
    }

    /// <summary>The PascalCase words of a key: <c>SASToken</c> is <c>SAS</c>, <c>Token</c>.</summary>
    private static string[] Words(string key) =>
        WordBreak.Split(key).SelectMany(p => p.Split(['_', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries)).ToArray();

    private static readonly Regex WordBreak = new(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.CultureInvariant);

    private static readonly Regex SecretInValue = new(
        @"(?:^|[;&?\s])(?:password|pwd|accountkey|sharedaccesskey|sharedaccesssignature|sig|instrumentationkey)\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
