using System.Security.Cryptography;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Plugins;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>A package registered for the first time.</summary>
/// <param name="Id">The new package's ID.</param>
/// <param name="PluginTypeCount">How many plug-in types Dataverse found in it, or null when it could not be read back.</param>
/// <param name="ReadBackProblem">Why the package could not be read back. It was created all the same.</param>
public sealed record NewPackageRegistration(Guid Id, int? PluginTypeCount, string? ReadBackProblem);

public sealed partial class PluginRegistrationService
{
    /// <inheritdoc />
    public async Task<PluginPackageResolution> ResolveNewPackageAsync(byte[] nupkgContent, string solutionName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionName))
            throw new PpdsException(ErrorCodes.Validation.RequiredField, "A new package needs a solution. Its publisher decides how the package's name starts.");
        try
        {
            var metadata = PluginPackageMetadataReader.Read(nupkgContent);
            return await ResolvePackageIdentityAsync(metadata.Id, metadata.Version, Convert.ToHexString(SHA256.HashData(nupkgContent)),
                solutionName, existingSelector: null, cancellationToken, progress: null, createOnly: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex) { throw PackageIdentityFailure("Package identity could not be resolved.", ex); }
    }

    /// <inheritdoc />
    public async Task<NewPackageRegistration> RegisterNewPackageAsync(byte[] nupkgContent, string solutionName, string registeredName,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.package.register");

        var resolution = await ResolveNewPackageAsync(nupkgContent, solutionName, cancellationToken);
        if (resolution.RegisteredName != registeredName)
            throw new PpdsException(ErrorCodes.Plugin.PackageIdentityChanged,
                $"The package would now be named '{resolution.RegisteredName}', not '{registeredName}', and that name cannot be changed later. Nothing was uploaded.");

        // Looks again right before the write, and refuses when a package with this identity has appeared.
        var id = await UpsertResolvedPackageAsync(resolution, nupkgContent, cancellationToken);
        try
        {
            await VerifyUploadedPackageAsync(resolution, id, cancellationToken);
            return new NewPackageRegistration(id, (await ListTypesForPackageAsync(id, cancellationToken)).Count, null);
        }
        catch (Exception ex)
        {
            // The package exists now, so this is not a failed registration: trying again would be refused as a duplicate.
            return new NewPackageRegistration(id, null, ex is PpdsException known ? known.UserMessage : "Its plug-in types could not be read.");
        }
    }
}
