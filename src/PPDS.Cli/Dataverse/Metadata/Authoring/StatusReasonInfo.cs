namespace PPDS.Dataverse.Metadata.Authoring;

/// <summary>Projection of a statuscode option value for list output.</summary>
public sealed class StatusReasonInfo
{
    /// <summary>Numeric option value.</summary>
    public int Value { get; set; }

    /// <summary>Display label.</summary>
    public string Label { get; set; } = "";

    /// <summary>Code of the state the reason belongs to; its meaning depends on the table.</summary>
    public int StateCode { get; set; }

    /// <summary>Label of that state on the table, such as Active, or Draft on a quote. Filled by the list only.</summary>
    public string StateLabel { get; set; } = "";

    /// <summary>Hex color string, or null.</summary>
    public string? Color { get; set; }
}
