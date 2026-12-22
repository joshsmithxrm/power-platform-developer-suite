using PPDS.Cli.Infrastructure.Output;

namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>A refusal while binding a command's connection options, before it can perform any work.</summary>
internal sealed class ProfileBindingException(string code, string message, Exception? inner = null)
    : PpdsException(code, message, inner)
{
    public ProfileBindingException(string message) : this(ErrorCodes.Validation.InvalidArguments, message) { }

    public int WriteTo(IOutputWriter writer)
    {
        var (error, exitCode) = ExceptionMapper.MapWithExitCode(this, debug: writer.DebugMode);
        writer.WriteError(error);
        return exitCode;
    }
}
