namespace PPDS.Cli.Services.ModelDrivenApps;

/// <summary>
/// Error codes for model-driven app operations.
/// </summary>
public static class ModelDrivenAppErrorCodes
{
    /// <summary>The specified model-driven app was not found.</summary>
    public const string AppNotFound = "ModelDrivenApp.AppNotFound";

    /// <summary>The specified entity (table) was not found in the environment.</summary>
    public const string EntityNotFound = "ModelDrivenApp.EntityNotFound";

    /// <summary>The entity is not present in the app's sitemap navigation.</summary>
    public const string EntityNotInApp = "ModelDrivenApp.EntityNotInApp";

    /// <summary>The entity is already present in the app's sitemap navigation.</summary>
    public const string EntityAlreadyInApp = "ModelDrivenApp.EntityAlreadyInApp";

    /// <summary>A form, view, or chart component was not found for the specified entity.</summary>
    public const string ComponentNotFound = "ModelDrivenApp.ComponentNotFound";

    /// <summary>Multiple components have the requested display name; use an ID.</summary>
    public const string ComponentAmbiguous = "ModelDrivenApp.ComponentAmbiguous";

    /// <summary>Multiple sitemap nodes have the requested title; use a stable node ID.</summary>
    public const string SitemapNodeAmbiguous = "ModelDrivenApp.SitemapNodeAmbiguous";

    /// <summary>The specified solution was not found.</summary>
    public const string SolutionNotFound = "ModelDrivenApp.SolutionNotFound";

    /// <summary>The sitemap XML failed XSD validation.</summary>
    public const string InvalidSitemapXml = "ModelDrivenApp.InvalidSitemapXml";

    /// <summary>Mutually exclusive arguments were both provided (e.g., --all and --form).</summary>
    public const string InvalidArguments = "ModelDrivenApp.InvalidArguments";

    /// <summary>Failed to list model-driven apps from Dataverse.</summary>
    public const string ListFailed = "ModelDrivenApp.ListFailed";

    /// <summary>Failed to retrieve model-driven app details from Dataverse.</summary>
    public const string GetFailed = "ModelDrivenApp.GetFailed";

    /// <summary>Failed to update the sitemap record in Dataverse.</summary>
    public const string UpdateFailed = "ModelDrivenApp.UpdateFailed";

    /// <summary>The draft could not be updated with its original row version.</summary>
    public const string StaleDraft = "ModelDrivenApp.StaleDraft";

    /// <summary>The specified Copilot (bot) was not found.</summary>
    public const string CopilotNotFound = "ModelDrivenApp.CopilotNotFound";

    /// <summary>Multiple Copilots matched the supplied name; disambiguation required.</summary>
    public const string CopilotAmbiguous = "ModelDrivenApp.CopilotAmbiguous";

    /// <summary>The Copilot is already wired into the app.</summary>
    public const string CopilotAlreadyInApp = "ModelDrivenApp.CopilotAlreadyInApp";

    /// <summary>The Copilot is not wired into the app.</summary>
    public const string CopilotNotInApp = "ModelDrivenApp.CopilotNotInApp";

    /// <summary>The target app does not support the model-driven app assistant agent feature.</summary>
    public const string CopilotAppUnsupported = "ModelDrivenApp.CopilotAppUnsupported";

    /// <summary>A mutating write was blocked on a Production-flagged environment without --confirm.</summary>
    public const string WriteBlockedOnProduction = "ModelDrivenApp.WriteBlockedOnProduction";
}
