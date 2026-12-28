using Microsoft.Xrm.Sdk.Metadata;

namespace PPDS.Cli.Services.Metadata.Authoring;

/// <summary>
/// Reads the date behaviour given for a new date column. It decides how Dataverse stores and shows every value of the
/// column, so text that names no behaviour, empty text included, is refused and never taken as the default.
/// </summary>
public static class DateTimeBehaviorText
{
    /// <summary>The refusal, for every surface. It does not repeat the text.</summary>
    public const string Refusal =
        "The date behaviour is not one PPDS knows. Give UserLocal, DateOnly or TimeZoneIndependent. Nothing was changed.";

    /// <summary>Reads a behaviour by its name, in any letter case.</summary>
    /// <param name="text">The text as given. Spaces around the name are ignored.</param>
    /// <returns>The behaviour, or null when the text names none.</returns>
    public static DateTimeBehavior? Read(string text) => text.Trim().ToLowerInvariant() switch
    {
        "userlocal" => DateTimeBehavior.UserLocal,
        "dateonly" => DateTimeBehavior.DateOnly,
        "timezoneindependent" => DateTimeBehavior.TimeZoneIndependent,
        _ => null
    };
}
