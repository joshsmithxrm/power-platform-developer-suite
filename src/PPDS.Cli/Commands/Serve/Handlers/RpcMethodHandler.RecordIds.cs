using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;

namespace PPDS.Cli.Commands.Serve.Handlers;

// Record ids in requests follow the rule of the command line (#1949). .NET's own GUID parser reads some damaged ids as
// the id of another record.
public partial class RpcMethodHandler
{
    /// <summary>Reads a parameter that must be a record id.</summary>
    private static Guid ReadRecordId(string? value, string parameter, string errorCode = ErrorCodes.Validation.RequiredField)
        => RecordIdText.TryParse(value, out var id)
            ? id
            : throw new RpcException(errorCode, $"The '{parameter}' parameter must be a valid GUID: {RecordIdText.Rule}");

    /// <summary>Reads a parameter that may be left out or empty, and must otherwise be a record id.</summary>
    private static Guid? ReadOptionalRecordId(string? value, string parameter)
        => string.IsNullOrWhiteSpace(value) ? null : ReadRecordId(value, parameter);

    /// <summary>Refuses text that is neither a name nor exactly a record id, where a request takes either.</summary>
    private static void RefuseDamagedRecordId(string? value, string parameter)
    {
        if (RecordIdText.IsDamagedId(value))
            throw new RpcException(ErrorCodes.Validation.InvalidValue,
                $"The '{parameter}' parameter resembles a record id but is not exactly one: {RecordIdText.Rule}");
    }
}
