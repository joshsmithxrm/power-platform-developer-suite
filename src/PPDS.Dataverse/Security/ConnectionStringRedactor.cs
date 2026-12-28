using System;
using System.Text.RegularExpressions;

namespace PPDS.Dataverse.Security
{
    /// <summary>
    /// Provides utilities for redacting sensitive information from connection strings
    /// before logging or displaying to users.
    /// </summary>
    internal static class ConnectionStringRedactor
    {
        /// <summary>
        /// The placeholder text used to replace sensitive values.
        /// </summary>
        public const string RedactedPlaceholder = "***REDACTED***";

        /// <summary>
        /// Keys in connection strings that contain sensitive data and should be redacted.
        /// </summary>
        private static readonly string[] SensitiveKeys =
        [
            "ClientSecret",
            "Password",
            "Secret",
            "Key",
            "Pwd",
            "Token",
            "ApiKey",
            "AccessToken",
            "RefreshToken",
            "SharedAccessKey",
            "AccountKey",
            "Credential"
        ];

        /// <summary>
        /// Pattern to match sensitive key-value pairs in connection strings.
        /// Matches: Key=Value; or Key=Value (at end) or Key="Value with spaces"
        /// </summary>
        private static readonly Regex SensitivePattern = BuildSensitivePattern();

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
        /// Redacts sensitive values from a connection string.
        /// </summary>
        /// <param name="connectionString">The connection string to redact.</param>
        /// <returns>The connection string with sensitive values replaced by <see cref="RedactedPlaceholder"/>.</returns>
        /// <example>
        /// <code>
        /// var redacted = ConnectionStringRedactor.Redact(
        ///     "AuthType=ClientSecret;Url=https://org.crm.dynamics.com;ClientId=xxx;ClientSecret=supersecret");
        /// // Returns: "AuthType=ClientSecret;Url=https://org.crm.dynamics.com;ClientId=xxx;ClientSecret=***REDACTED***"
        /// </code>
        /// </example>
        public static string Redact(string? connectionString)
        {
            if (string.IsNullOrEmpty(connectionString))
            {
                return connectionString ?? string.Empty;
            }

            return SensitivePattern.Replace(RedactOtherForms(connectionString), match =>
            {
                var key = match.Groups["key"].Value;
                var separator = match.Groups["separator"].Value;
                return $"{key}{separator}{RedactedPlaceholder}";
            });
        }

        /// <summary>
        /// Redacts sensitive values from an exception message that may contain connection string data.
        /// </summary>
        /// <param name="message">The exception message to redact.</param>
        /// <returns>The message with sensitive values redacted.</returns>
        public static string RedactExceptionMessage(string? message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return message ?? string.Empty;
            }

            // Apply the same redaction pattern
            var result = SensitivePattern.Replace(RedactOtherForms(message), match =>
            {
                var key = match.Groups["key"].Value;
                var separator = match.Groups["separator"].Value;
                return $"{key}{separator}{RedactedPlaceholder}";
            });

            return result;
        }

        /// <summary>
        /// Checks if a string appears to contain a connection string with sensitive data.
        /// </summary>
        /// <param name="value">The string to check.</param>
        /// <returns>True if the string appears to contain sensitive connection string data.</returns>
        public static bool ContainsSensitiveData(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            return SensitivePattern.IsMatch(value) || OtherFormsPattern.IsMatch(value);
        }

        private static string RedactOtherForms(string text)
            => OtherFormsPattern.Replace(text, match => match.Groups["before"].Value + RedactedPlaceholder);

        private static Regex BuildSensitivePattern()
        {
            // Build pattern: (ClientSecret|Password|Secret|...)=([^;]*|"[^"]*")
            // The PublicKeyToken in an assembly's full name is public. Taking it for a secret would also cut off the
            // rest of the message, which says what is wrong with the assembly.
            var keyPattern = string.Join("|", SensitiveKeys).Replace("|Token|", @"|(?<!\bPublicKey)Token|");

            // Match: Key=Value or Key="Quoted Value"
            // Captures: key (the sensitive key name), separator (=), and value
            var pattern = $@"(?<key>{keyPattern})(?<separator>\s*=\s*)(?:""[^""]*""|[^;]*)";

            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        }
    }
}
