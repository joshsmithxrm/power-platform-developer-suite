using System.CommandLine;
using System.Text;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Infrastructure.Output;

/// <summary>The <c>--output</c> option of commands whose text people save and use again (#2527).</summary>
/// <remarks>
/// PowerShell decodes what a program writes and can damage it, also with <c>&gt;</c>. A file that ppds writes itself is
/// UTF-8 without a byte order mark in every shell. A file that exists is never replaced.
/// </remarks>
internal static class OutputFile
{
    /// <summary>Adds the option, which <paramref name="command"/> takes only together with <paramref name="needed"/>.</summary>
    /// <param name="command">The command.</param>
    /// <param name="content">What the file holds, such as "FormXML".</param>
    /// <param name="needed">The option that selects this content, such as "--raw".</param>
    /// <param name="isSelected">Whether the command line has <paramref name="needed"/>.</param>
    internal static Option<string?> AddTo(Command command, string content, string needed, Func<System.CommandLine.Parsing.CommandResult, bool> isSelected)
    {
        var option = new Option<string?>("--output", "-o")
        {
            Description = $"Save the {content} to this new file as UTF-8 instead of writing it to stdout. Needs {needed}"
        };
        command.Options.Add(option);
        command.Validators.Add(result =>
        {
            // Without a value, the parser itself says so.
            if (result.GetResult(option) is not { Tokens: [.., var name] }) return;
            if (string.IsNullOrWhiteSpace(name.Value))
            {
                result.AddError("--output needs a file name.");
                return;
            }

            try
            {
                if (!isSelected(result)) result.AddError($"--output saves the {content}. Add {needed}.");
            }
            catch (InvalidOperationException)
            {
                // The value of the other option cannot be read, such as "-f xml". The parser itself says so.
            }
        });
        return option;
    }

    /// <summary>Refuses a file that cannot be written, before the command connects.</summary>
    /// <exception cref="PpdsException">The file exists, or its folder does not.</exception>
    internal static void EnsureNew(string? path)
    {
        if (path is null) return;
        if (Directory.Exists(path)) throw new PpdsException(ErrorCodes.Validation.InvalidValue, $"'{path}' is a folder. Name a new file.");
        if (Path.Exists(path)) throw Exists(path);
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path))))
            throw new PpdsException(ErrorCodes.Validation.DirectoryNotFound, $"The folder of '{path}' does not exist. Create it and try again.");
    }

    /// <summary>Writes the file, and says so: as the result with JSON output, otherwise on stderr.</summary>
    /// <exception cref="PpdsException">There is no text, or the file was made since <see cref="EnsureNew"/>.</exception>
    internal static async Task WriteAsync(string path, string? text, IOutputWriter writer, CancellationToken cancellationToken)
    {
        if (text is null)
            throw new PpdsException(ErrorCodes.Operation.NotFound, "Dataverse returned no text to save, so no file was written.");

        var fullPath = Path.GetFullPath(path);
        FileStream stream;
        try
        {
            stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write);
        }
        catch (IOException) when (Path.Exists(fullPath))
        {
            throw Exists(path);
        }

        try
        {
            await using (stream.ConfigureAwait(false))
                await stream.WriteAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // This command made the file, and a part of the text must not pass for all of it.
            File.Delete(fullPath);
            throw;
        }

        if (writer.IsJsonMode)
            writer.WriteSuccess(new { path = fullPath });
        else
            Console.Error.WriteLine($"Saved to {fullPath}");
    }

    private static PpdsException Exists(string path)
        => new(ErrorCodes.Validation.InvalidValue, $"'{path}' already exists, and --output does not replace files. Use another name, or delete the file first.");
}
