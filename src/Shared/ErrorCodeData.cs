namespace PPDS.Internal;

/// <summary>
/// How a library says which error code a failure has, in <see cref="System.Exception.Data"/>. The CLI, the extension's
/// daemon and the MCP server read it. Without it, they can only call an <see cref="System.InvalidOperationException"/>
/// an internal error, also when the user can correct what caused it (#1672).
/// </summary>
/// <remarks>Compiled into PPDS.Auth, PPDS.Dataverse and PPDS.Migration from one source file.</remarks>
internal static class ErrorCodeData
{
    /// <summary>The key. <c>ErrorExitCodes.DataKey</c> in PPDS.Cli is the same text.</summary>
    internal const string Key = "PPDS.ErrorCode";
}
