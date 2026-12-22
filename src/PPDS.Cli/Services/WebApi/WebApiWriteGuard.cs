using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Environment;

namespace PPDS.Cli.Services.WebApi;

public static class WebApiWriteGuard
{
    public static bool IsMutating(HttpMethod method)
        => method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options;

    public static bool IsBlocked(HttpMethod method, ProtectionLevel level, bool isConfirmed)
        => IsMutating(method) && IsBlocked(level, isConfirmed);

    /// <summary>
    /// Guard for SDK-based writes (no HTTP method to inspect — the operation is always mutating).
    /// Blocks on a Production-flagged environment unless the caller confirmed with --confirm. A value that is not
    /// a defined level is Production (#1829).
    /// </summary>
    public static bool IsBlocked(ProtectionLevel level, bool isConfirmed)
        => (level == ProtectionLevel.Production || !Enum.IsDefined(level)) && !isConfirmed;

    /// <summary>The refusal text.</summary>
    /// <param name="environmentUrl">The environment the write would have reached.</param>
    /// <param name="missingTypeNote">The result of <see cref="WriteProtectionResolver.ExplainMissingType"/>.</param>
    internal static string DescribeBlocked(string environmentUrl, string missingTypeNote)
        => $"Mutating request blocked on Production environment '{environmentUrl}'. Add --confirm to proceed.{missingTypeNote}";
}
