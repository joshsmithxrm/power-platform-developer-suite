using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Extraction;
using PPDS.Dataverse.Generated;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>An assembly registered for the first time.</summary>
/// <param name="Id">The new assembly's ID.</param>
/// <param name="UnclassifiedTypeNames">
/// Public classes that were left out: their base class is in an assembly that is not in the file, so it is not
/// known whether they are plug-ins.
/// </param>
public sealed record NewAssemblyRegistration(Guid Id, IReadOnlyList<string> UnclassifiedTypeNames);

public sealed partial class PluginRegistrationService
{
    /// <inheritdoc />
    public async Task<NewAssemblyRegistration> RegisterNewAssemblyAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.assembly.register");

        var name = ReadAssemblyName(content);
        var (typeNames, unclassified) = ReadPluginTypeNames(content);

        // Every assembly with the name counts, hidden ones too: this only ever creates.
        var registered = await ListAssembliesAsync(name, new PluginListOptions(IncludeHidden: true, IncludeMicrosoft: true), cancellationToken);
        if (registered.Count > 0)
            throw new PpdsException(ErrorCodes.Operation.Duplicate,
                $"An assembly named '{name}' is already registered ({registered[0].Id}). Nothing was uploaded. " +
                "To replace its build, update that assembly, or the package it belongs to.");

        var assembly = new PluginAssembly
        {
            Id = Guid.NewGuid(),
            Name = name,
            Content = Convert.ToBase64String(content),
            IsolationMode = pluginassembly_isolationmode.Sandbox,
            SourceType = pluginassembly_sourcetype.Database
        };
        // One transaction: a type that Dataverse refuses must not leave an assembly behind, because
        // registering the corrected file would then be refused as a duplicate.
        var request = new ExecuteTransactionRequest { Requests = [new CreateRequest { Target = assembly }] };
        foreach (var typeName in typeNames)
        {
            request.Requests.Add(new CreateRequest
            {
                Target = new PluginType
                {
                    PluginAssemblyId = assembly.ToEntityReference(),
                    TypeName = typeName,
                    FriendlyName = typeName,
                    Name = typeName
                }
            });
        }

        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        try
        {
            var id = await SendUploadAsync("assembly", async () =>
            {
                await ExecuteAsync(request, client, cancellationToken);
                return assembly.Id;
            });
            return new NewAssemblyRegistration(id, unclassified);
        }
        catch (PpdsException ex) when (ex.ErrorCode == ErrorCodes.Plugin.UploadRefused && !IsSigned(content))
        {
            throw new PpdsException(ex.ErrorCode,
                $"{ex.UserMessage} The assembly is not signed. Only a plug-in package (.nupkg) can contain an unsigned assembly: sign it, or register a package that contains it.", ex);
        }
    }

    /// <summary>
    /// The plug-in classes in an assembly file, and those of which it is not known because their base class is in an assembly
    /// that is not next to the file. Null when they cannot be read. This runs after the upload, so it never throws: the
    /// assembly is registered whatever is wrong with its classes.
    /// </summary>
    /// <param name="assemblyPath">The assembly file.</param>
    /// <param name="reason">Why the classes cannot be read, when PPDS has words for it.</param>
    internal static (IReadOnlyList<string> PluginTypeNames, IReadOnlyList<string> Unclassified)? FindPluginTypeNames(
        string assemblyPath, out string? reason)
    {
        reason = null;
        try
        {
            var (typeNames, unclassified) = AssemblyExtractor.ReadPluginTypeNames(assemblyPath);
            return ([.. typeNames.Order(StringComparer.Ordinal)], unclassified);
        }
        catch (Exception ex)
        {
            reason = (ex as PpdsException)?.UserMessage;
            return null;
        }
    }

    private static bool IsSigned(byte[] content)
    {
        using var peReader = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(content, writable: false));
        return !System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader).GetAssemblyDefinition().PublicKey.IsNil;
    }

    /// <summary>The plug-in classes in an assembly file. A file without one is refused.</summary>
    private static (List<string> PluginTypeNames, List<string> Unclassified) ReadPluginTypeNames(byte[] content)
    {
        // The extractor reads a file, and looks for referenced assemblies next to it.
        var directory = Directory.CreateTempSubdirectory("ppds-assembly-");
        try
        {
            var path = Path.Combine(directory.FullName, "assembly.dll");
            File.WriteAllBytes(path, content);
            var (typeNames, unclassified) = AssemblyExtractor.ReadPluginTypeNames(path);
            if (typeNames.Count == 0)
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    "The file has no plug-in class. Nothing was uploaded. A plug-in is a public class that implements IPlugin.");
            return ([.. typeNames], unclassified);
        }
        catch (BadImageFormatException ex)
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The file is damaged: its classes cannot be read. Nothing was uploaded. Build the assembly again and choose the new file.", ex);
        }
        catch (AssemblyExtractor.UnresolvedMetadataTypeException ex)
        {
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                "No plug-in class was found, and a class in the file depends on an assembly that is not in it. Nothing was uploaded. " +
                "Register it with 'ppds plugins extract --reference-dir <build output folder>' and 'ppds plugins deploy'.", ex);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
