using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Extraction;
using PPDS.Dataverse.Generated;

namespace PPDS.Cli.Plugins.Registration;

public sealed partial class PluginRegistrationService
{
    /// <inheritdoc />
    public async Task<Guid> RegisterNewAssemblyAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.assembly.register");

        var name = ReadAssemblyName(content);
        var typeNames = ReadPluginTypeNames(content);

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
        return await SendUploadAsync("assembly", async () =>
        {
            await ExecuteAsync(request, client, cancellationToken);
            return assembly.Id;
        });
    }

    /// <summary>The plug-in classes in an assembly file. A file without one is refused.</summary>
    private static List<string> ReadPluginTypeNames(byte[] content)
    {
        // The extractor reads a file, and looks for referenced assemblies next to it.
        var directory = Directory.CreateTempSubdirectory("ppds-assembly-");
        try
        {
            var path = Path.Combine(directory.FullName, "assembly.dll");
            File.WriteAllBytes(path, content);
            using var extractor = AssemblyExtractor.Create(path);
            var typeNames = extractor.Extract().RuntimePluginTypeNames;
            if (typeNames.Count == 0)
                throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                    "The file has no plug-in class. Nothing was uploaded. A plug-in is a public class that implements IPlugin.");
            return [.. typeNames];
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
