using System.Text.RegularExpressions;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Redacts sensitive values (client secrets, passwords, tokens, etc.) from
/// strings before they are surfaced in exception messages or logs.
/// </summary>
/// <remarks>
/// <para>
/// This mirrors the behaviour of
/// <c>PPDS.Dataverse.Security.ConnectionStringRedactor</c> but is duplicated
/// inside <c>PPDS.Auth</c> so this project can remain free of a dependency
/// on <c>PPDS.Dataverse</c>. Keep the two implementations in sync; the
/// authoritative copy is the one in <c>PPDS.Dataverse</c>.
/// </para>
/// </remarks>
internal static class SensitiveValueRedactor
{
    /// <summary>
    /// Placeholder used to replace sensitive values.
    /// </summary>
    public const string RedactedPlaceholder = "***REDACTED***";

    // Keep in sync with ConnectionStringRedactor, also in leaving out PublicKeyToken, which is not a secret.
    private static readonly Regex Pattern = new(
        @"(?<key>ClientSecret|Password|Secret|Key|Pwd|(?<!\bPublicKey)Token|ApiKey|AccessToken|RefreshToken|SharedAccessKey|AccountKey|Credential)(?<separator>\s*=\s*)(?:""[^""]*""|[^;]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Secrets in other forms: a JSON property, a token after "Bearer", and a token (JWT) on its own. The JSON names are a
    /// closed list, because names such as "primaryKey" or "PublicKeyToken" are not secret. The quotes can be escaped.
    /// </summary>
    private static readonly Regex OtherFormsPattern = new(
        @"(?<before>(?:\\{1,8}u0022|\\{0,8}"")(?:client[_-]?secret|password|pwd|secret|access[_-]?token|refresh[_-]?token|id[_-]?token|token|api[_-]?key|account[_-]?key|shared[_-]?access[_-]?key|client[_-]?assertion|assertion)(?:\\{1,8}u0022|\\{0,8}"")\s*:\s*(?<quote>\\{1,8}u0022|\\{0,8}""))(?:(?!(?<!\\)\k<quote>).)*"
        + @"|(?<before>(?<=^|[^A-Za-z0-9_]|\\[nrt]|\\u[0-9a-f]{4})Bearer(?:\s+|%20))[A-Za-z0-9._~+/-]{20,}=*"
        + @"|(?<=^|[^A-Za-z0-9_]|\\[nrt]|\\u[0-9a-f]{4})eyJ[A-Za-z0-9_-]{8,8000}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)*",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Redacts sensitive values from a string.
    /// </summary>
    /// <param name="message">The string to redact (may be null).</param>
    /// <returns>A redacted copy, or empty string when <paramref name="message"/> is null/empty.</returns>
    public static string Redact(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message ?? string.Empty;
        }

        message = OtherFormsPattern.Replace(message, match => match.Groups["before"].Value + RedactedPlaceholder);
        return Pattern.Replace(message, match =>
        {
            var key = match.Groups["key"].Value;
            var separator = match.Groups["separator"].Value;
            return $"{key}{separator}{RedactedPlaceholder}";
        });
    }
}
