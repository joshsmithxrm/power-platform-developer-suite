using System.ServiceModel;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// Says why Dataverse refused a request, for the clients of the daemon and the MCP server, which would otherwise see
/// only "Internal error" (#2357, #2414, #2418, #2420). The text has no record ids and no server stack trace, known
/// secret keys are redacted from it, and its length is limited, because a plug-in can write any text into it.
/// </summary>
public static partial class DataverseRefusal
{
    private const int MaxReasonLength = 2000;
    /// <summary>How much of the text is searched. More than is shown, because leaving out ids and a stack trace shortens it.</summary>
    private const int MaxSearchedLength = 10_000;
    private const int MaxNamedComponents = 5;
    private const int PrivilegeDenied = unchecked((int)0x80040220);

    /// <summary>The fault Dataverse answered with, or null when <paramref name="ex"/> has another cause.</summary>
    internal static FaultException<OrganizationServiceFault>? Find(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is FaultException<OrganizationServiceFault> fault)
                return fault;
        }

        return null;
    }

    /// <summary>
    /// Not an <c>Auth.*</c> code for a missing privilege: clients answer those by offering a new sign-in, which
    /// would not help.
    /// </summary>
    internal static string Code(FaultException<OrganizationServiceFault> fault)
        => fault.Detail?.ErrorCode == PrivilegeDenied || MissingPrivilege().IsMatch(Searched(fault))
            ? ErrorCodes.External.MissingPrivilege
            : ErrorCodes.External.DataverseRefused;

    /// <summary>Why Dataverse refused, as a message of its own.</summary>
    /// <param name="fault">The fault that Dataverse returned.</param>
    public static string Reason(FaultException<OrganizationServiceFault> fault)
    {
        ArgumentNullException.ThrowIfNull(fault);

        var text = Text(fault);
        if (text == NoReason(fault))
            return $"Dataverse refused the request and gave {text}";
        return MissingPrivilege().IsMatch(Searched(fault)) || UnknownTable(fault) is not null ? text : $"Dataverse refused the request: {text}";
    }

    /// <summary>
    /// Dataverse's text for use in a longer message. A missing privilege is named without the ids Dataverse puts around it.
    /// </summary>
    internal static string Text(FaultException<OrganizationServiceFault> fault)
    {
        var text = Searched(fault);
        if (MissingPrivilege().Match(text) is { Success: true } missing)
        {
            var table = missing.Groups["table"] is { Success: true } named ? $" for the table '{named.Value}'" : "";
            return $"The signed-in user is missing the Dataverse privilege {missing.Groups["privilege"].Value}{table}. " +
                "An administrator can add it to one of the user's security roles.";
        }

        if (UnknownTable(fault) is { } unknownTable)
            return unknownTable;

        text = RecordId().Replace(ConnectionStringRedactor.RedactExceptionMessage(StackTrace().Replace(text, "")), "(id)");
        if (string.IsNullOrWhiteSpace(text))
            return NoReason(fault);
        return text.Length > MaxReasonLength ? text[..MaxReasonLength] + " (cut off)" : text;
    }

    /// <summary>
    /// Says that a table does not exist, when Dataverse refused a request for that. Its own text names an empty id too.
    /// Null for any other refusal. The code stays that of a refusal until the next major version (#2621).
    /// </summary>
    internal static string? UnknownTable(FaultException<OrganizationServiceFault> fault)
        => TableNotFound().Match(Searched(fault)) is { Success: true } match
            ? $"Table '{match.Groups["table"].Value}' does not exist in this environment. Use the logical name of a table."
            : null;

    private static string NoReason(FaultException<OrganizationServiceFault> fault) => $"no reason (error 0x{fault.Detail?.ErrorCode ?? 0:X8}).";

    private static string Searched(FaultException<OrganizationServiceFault> fault)
        => Original(fault) is { Length: > MaxSearchedLength } text ? text[..MaxSearchedLength] : Original(fault);

    /// <summary>Dataverse sends its text in two places. Without the fault's reason, .NET puts a sentence of its own there.</summary>
    private static string Original(FaultException<OrganizationServiceFault> fault)
        => fault.Detail?.Message is { } detail && !string.IsNullOrWhiteSpace(detail) ? detail : fault.Message ?? string.Empty;

    /// <summary>
    /// The message of a PPDS refusal, followed by what it leaves out: the names of the components that block a
    /// deletion, and Dataverse's reason.
    /// </summary>
    /// <param name="ex">The refusal.</param>
    public static string Message(PpdsException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var message = ex.UserMessage;
        if (ex is DeleteRefusalException { Context: { } context } && context.TryGetValue("preview", out var value) && value is MetadataDeletePreviewResult preview)
        {
            var names = preview.BlockingComponents.Select(c => c.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
            if (names.Count > 0)
                message += $" In use by: {string.Join(", ", names.Take(MaxNamedComponents))}{(names.Count > MaxNamedComponents ? $", and {names.Count - MaxNamedComponents} more" : "")}.";
        }

        if (Find(ex) is not { } fault)
            return message;

        // A message that already quotes Dataverse gets the same text without ids in its place.
        var text = Text(fault);
        foreach (var original in new[] { Original(fault), fault.Message })
        {
            if (!string.IsNullOrWhiteSpace(original))
                message = message.Replace(original, text, StringComparison.Ordinal);
        }

        // PPDS already says that the record does not exist; Dataverse's text only repeats it.
        var isNotFound = ex is PpdsNotFoundException || ex.ErrorCode.EndsWith(".NotFound", StringComparison.Ordinal);
        return isNotFound || message.Contains(text, StringComparison.Ordinal) ? message : $"{message} {Reason(fault)}";
    }

    /// <summary>
    /// The error of a FetchXML query that PPDS did not send or complete, when its author can act on it; null for any
    /// other failure. A refusal by Dataverse is not one of these: <see cref="Reason"/> words it.
    /// </summary>
    /// <param name="exception">What the query executor threw.</param>
    public static PpdsException? OfFetchXml(Exception exception) => Find(exception) is not null ? null : exception switch
    {
        QueryExecutionException query => new PpdsException(query.ErrorCode, query.Message, query),
        XmlException xml => new PpdsException(ErrorCodes.Query.InvalidFetchXml, $"Invalid FetchXML: {xml.Message}", xml),
        ArgumentException { ParamName: "fetchXml" } argument => new PpdsException(ErrorCodes.Query.InvalidFetchXml,
            argument.Message.Replace(" (Parameter 'fetchXml')", "", StringComparison.Ordinal), argument),
        _ => null
    };

    // Dataverse's own wording: "Principal user (Id=...) is missing prvReadAccount privilege (Id=...) on OTC=1 for entity 'account'".
    [GeneratedRegex(@"\bis missing (?<privilege>prv\w+) privilege\b(?:.*?\bfor entity '(?<table>\w+)')?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex MissingPrivilege();

    // Only the empty id: with another one Dataverse looked the table up by its id, not by its name.
    [GeneratedRegex(@"\bCould not find an entity with name '?(?<table>\w+)'? and id \{?0{8}-(?:0{4}-){3}0{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableNotFound();

    // Dataverse can add the stack trace of its own code to the text, for example for a table name that exists.
    [GeneratedRegex(@"\r?\n[ \t]*at [^\s(]+\(.*", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex StackTrace();

    [GeneratedRegex(@"\{?\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b\}?|\b[0-9a-f]{32}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RecordId();
}
