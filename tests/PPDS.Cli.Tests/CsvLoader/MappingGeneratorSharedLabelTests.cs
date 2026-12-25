using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.CsvLoader;
using Xunit;
using static PPDS.Cli.Tests.Services.Data.ColumnValueTestSupport;

namespace PPDS.Cli.Tests.CsvLoader;

/// <summary>
/// <c>data load --generate-mapping</c> does not choose between columns that have the same display name.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MappingGeneratorSharedLabelTests : IDisposable
{
    private readonly TempCsvFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static StringAttributeMetadata Column(string name, string label)
    {
        var column = new StringAttributeMetadata { LogicalName = name, IsValidForUpdate = true, DisplayName = new Label() };
        typeof(Label).GetProperty("UserLocalizedLabel")!.SetValue(column.DisplayName, new LocalizedLabel(label, 1033));
        return column;
    }

    private async Task<ColumnMappingEntry> MapAsync(string header, params AttributeMetadata[] columns)
    {
        var metadata = new EntityMetadata { LogicalName = "account" };
        typeof(EntityMetadata).GetProperty("Attributes")!.SetValue(metadata, columns);

        var config = await new MappingGenerator().GenerateAsync(_files.Csv($"{header}\n555\n"), metadata);

        return config.Columns[header];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_display_name_of_two_columns_is_not_matched_and_both_are_named(bool reversed)
    {
        AttributeMetadata[] columns = [Column("new_phone", "Phone"), Column("old_phone", "Phone")];
        if (reversed) Array.Reverse(columns);

        var entry = await MapAsync("Phone", columns);

        Assert.Null(entry.Field);
        Assert.Equal("needs-configuration", entry.Status);
        Assert.Equal(["new_phone", "old_phone"], entry.SimilarAttributes!);
        Assert.Contains("new_phone, old_phone", entry.Note);
    }

    [Fact]
    public async Task A_logical_name_wins_over_a_display_name_that_two_columns_have()
    {
        var entry = await MapAsync("phone", Column("new_phone", "Phone"), Column("phone", "Phone"));

        Assert.Equal("phone", entry.Field);
    }
}
