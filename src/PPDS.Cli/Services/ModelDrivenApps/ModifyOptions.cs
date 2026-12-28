namespace PPDS.Cli.Services.ModelDrivenApps;

/// <summary>
/// Shared options for write operations that support solution and publish.
/// </summary>
/// <param name="Solution">Optional solution to add the app/sitemap to.</param>
/// <param name="Publish">Publish the app after the change.</param>
public sealed record ModifyOptions(string? Solution, bool Publish);
