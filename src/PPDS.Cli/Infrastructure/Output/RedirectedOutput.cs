using System.Text;

namespace PPDS.Cli.Infrastructure.Output;

/// <summary>Writes output that goes to a file or another program as UTF-8 (#2527).</summary>
/// <remarks>
/// On Windows, .NET encodes it for the old code page of the console, and a character that the code page lacks becomes
/// a question mark. Only the writers are replaced: setting <see cref="Console.OutputEncoding"/> would change the user's
/// console, also after the command has ended. In the console window nothing changes.
/// </remarks>
internal static class RedirectedOutput
{
    internal static void UseUtf8()
    {
        if (Console.IsOutputRedirected) Console.SetOut(Utf8(Console.OpenStandardOutput()));
        if (Console.IsErrorRedirected) Console.SetError(Utf8(Console.OpenStandardError()));
    }

    private static StreamWriter Utf8(Stream stream) => new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
}
