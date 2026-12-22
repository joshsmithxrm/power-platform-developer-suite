using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>How a package would be registered for the first time.</summary>
/// <param name="RegisteredName">The name it would get. It cannot be changed later.</param>
/// <param name="UnderOtherPublishers">Registered packages with the same ID after another publisher's prefix.</param>
public sealed record NewPackagePlan(string RegisteredName, IReadOnlyList<string> UnderOtherPublishers);

/// <summary>A package registered for the first time.</summary>
/// <param name="Id">The new package's ID.</param>
/// <param name="PluginTypeCount">How many plug-in types Dataverse found in it, or null when it could not be read back.</param>
/// <param name="ReadBackProblem">Why the package could not be read back. It was created all the same.</param>
public sealed record NewPackageRegistration(Guid Id, int? PluginTypeCount, string? ReadBackProblem);

public sealed partial class PluginRegistrationService
{
    /// <inheritdoc />
    public async Task<NewPackagePlan> ResolveNewPackageAsync(byte[] nupkgContent, string solutionName, CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveCreateAsync(nupkgContent, solutionName, cancellationToken);
        var packages = await ListPackagesAsync(null, new PluginListOptions(IncludeMicrosoft: true), cancellationToken);
        // A publisher's prefix has no underscore, so 'dev_Contoso_Plugin' is not package 'Plugin'.
        return new NewPackagePlan(resolution.RegisteredName,
            [.. packages.Select(package => package.UniqueName).OfType<string>()
                .Where(name => name.IndexOf('_') is > 0 and var end && EqualsIdentity(name[(end + 1)..], resolution.ArtifactId))]);
    }

    private Task<PluginPackageResolution> ResolveCreateAsync(byte[] nupkgContent, string solutionName, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(solutionName)
            ? throw new PpdsException(ErrorCodes.Validation.RequiredField, "A new package needs a solution. Its publisher decides how the package's name starts.")
            : ResolvePackageAsync(nupkgContent, solutionName, existingSelector: null, createOnly: true, cancellationToken, progress: null);

    /// <inheritdoc />
    public async Task<NewPackageRegistration> RegisterNewPackageAsync(byte[] nupkgContent, string solutionName, string registeredName,
        CancellationToken cancellationToken = default)
    {
        _guard.EnsureCanMutate("plugins.package.register");

        var resolution = await ResolveCreateAsync(nupkgContent, solutionName, cancellationToken);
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
            return new NewPackageRegistration(id, null, ex switch
            {
                PpdsException { ErrorCode: ErrorCodes.Plugin.NotFound } => "Dataverse did not return it. Refresh the list to see whether it is there.",
                PpdsException known => known.UserMessage,
                _ => "Its plug-in types could not be read."
            });
        }
    }
}
