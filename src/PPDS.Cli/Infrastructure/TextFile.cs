using System.Text;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Infrastructure;

/// <summary>Reads text that a command stores or sends (#2527).</summary>
/// <remarks>
/// <see cref="File.ReadAllText(string)"/> replaces every byte that is not valid UTF-8, so a file in an old Windows
/// encoding would reach Dataverse with damaged characters and without a message. Here such a file is refused. A UTF-16
/// file is read when it starts with a byte order mark, as the one that <c>&gt;</c> writes in Windows PowerShell does.
/// </remarks>
internal static class TextFile
{
    private static readonly Encoding[] Marked =
        [new UTF8Encoding(true, true), new UTF32Encoding(false, true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)];

    /// <summary>Reads a file.</summary>
    /// <exception cref="PpdsException">With <see cref="ErrorCodes.Validation.InvalidValue"/> when the file is not valid UTF-8.</exception>
    internal static async Task<string> ReadAsync(string path, CancellationToken cancellationToken)
        => Decode(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), NameOf(path));

    /// <inheritdoc cref="ReadAsync"/>
    internal static string Read(string path) => Decode(File.ReadAllBytes(path), NameOf(path));

    private static string NameOf(string path) => $"The file '{Path.GetFileName(path)}'";

    /// <summary>Reads what another program sends to standard input.</summary>
    /// <exception cref="PpdsException">With <see cref="ErrorCodes.Validation.InvalidValue"/> when the text is not valid UTF-8.</exception>
    internal static async Task<string> ReadStandardInputAsync(CancellationToken cancellationToken)
    {
        await using var input = Console.OpenStandardInput();
        using var bytes = new MemoryStream();
        await input.CopyToAsync(bytes, cancellationToken).ConfigureAwait(false);
        return Decode(bytes.ToArray(), "The text on standard input");
    }

    internal static string Decode(byte[] bytes, string source)
    {
        // UTF-32 comes before UTF-16, whose byte order mark is the start of its own.
        var encoding = Marked.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.Preamble));
        var start = encoding?.Preamble.Length ?? 0;
        encoding ??= Marked[0];
        try
        {
            return encoding.GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException ex)
        {
            var line = bytes.AsSpan(start, Math.Clamp(ex.Index, 0, bytes.Length - start)).Count((byte)'\n') + 1;
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"{source} is not valid {(encoding is UTF8Encoding ? "UTF-8" : "Unicode")} text (line {line}). Save it as UTF-8 and try again.", ex);
        }
    }
}
