using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.CsvLoader;
using Xunit;
using static PPDS.Cli.Tests.Services.Data.ColumnValueTestSupport;

namespace PPDS.Cli.Tests.CsvLoader;

/// <summary>
/// <c>data load --generate-mapping</c> maps the record id column to the table's primary id, as <c>data load</c> without a
/// mapping does, although the primary id cannot be updated.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MappingGeneratorRecordIdTests : IDisposable
{
    private readonly TempCsvFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static EntityMetadata Widget()
    {
        var metadata = new EntityMetadata { LogicalName = "test_widget" };
        typeof(EntityMetadata).GetProperty("PrimaryIdAttribute")!.SetValue(metadata, "test_widgetid");
        var id = new UniqueIdentifierAttributeMetadata { LogicalName = "test_widgetid", IsValidForCreate = true, IsValidForUpdate = false };
        id.DisplayName = new Microsoft.Xrm.Sdk.Label { };
        typeof(Microsoft.Xrm.Sdk.Label).GetProperty("UserLocalizedLabel")!.SetValue(
            id.DisplayName, new Microsoft.Xrm.Sdk.LocalizedLabel("Widget", 1033));
        AttributeMetadata[] columns =
        [
            id,
            new StringAttributeMetadata { LogicalName = "test_name", IsValidForUpdate = true },
        ];
        typeof(EntityMetadata).GetProperty("Attributes")!.SetValue(metadata, columns);
        return metadata;
    }

    [Theory]
    [InlineData("test_widgetid")]
    [InlineData("widgetid")]
    public async Task The_record_id_column_is_mapped_to_the_primary_id(string header)
    {
        var csv = _files.Csv($"{header},test_name\n{Guid.NewGuid()},new name\n");

        var config = await new MappingGenerator().GenerateAsync(csv, Widget());

        Assert.Equal("test_widgetid", config.Columns[header].Field);
    }

    [Fact]
    public async Task A_column_named_as_the_table_is_not_taken_for_the_record_id_but_suggests_it()
    {
        var csv = _files.Csv("widget\nfirst\n");

        var entry = (await new MappingGenerator().GenerateAsync(csv, Widget())).Columns["widget"];

        Assert.Null(entry.Field);
        Assert.Contains("test_widgetid", entry.SimilarAttributes!);
    }
}
