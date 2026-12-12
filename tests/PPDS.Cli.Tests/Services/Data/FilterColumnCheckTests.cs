using FluentAssertions;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// The check of a <c>data schema --filter</c> against the table's columns (#1923): a value on a date and time column is
/// admitted only in the one form whose meaning does not depend on the user's time zone or culture, by the column's
/// behaviour; values on every other column are stored as typed; a column the table does not have is refused.
/// </summary>
public class FilterColumnCheckTests
{
    private static AttributeMetadataDto Column(string name, string type, string? behaviour = null) => new()
    {
        LogicalName = name,
        DisplayName = name,
        SchemaName = name,
        AttributeType = type,
        DateTimeBehavior = behaviour,
    };

    private static readonly AttributeMetadataDto[] Columns =
    {
        Column("name", "String"),
        Column("accountnumber", "String"),
        Column("telephone1", "String"),
        Column("description", "Memo"),
        Column("numberofemployees", "Integer"),
        Column("revenue", "Money"),
        Column("statecode", "State"),
        Column("createdon", "DateTime", "UserLocal"),
        Column("birthdate", "DateTime", "DateOnly"),
        Column("tzi", "DateTime", "TimeZoneIndependent"),
        Column("nobehaviour", "DateTime"),
    };

    private static void Check(string filter) =>
        FilterTranspiler.CheckColumns("account", FilterTranspiler.TranspileToFetchXmlFilter("account", filter), Columns);

    /// <summary>
    /// Every form the reviews found sent as typed, plus neighbours: none is the admitted form of any behaviour.
    /// </summary>
    public static TheoryData<string> NotAdmittedOnAnyDateColumn => new()
    {
        "2024-01", "2024-1", "2024/1", "01/2024",
        "2024 01 01", "01 02 2024",
        "1/2", "01-02", "12/31",
        "10:00", "10:00 PM", "10:00:00Z",
        "2024/01/01", "2024.01.01", "20240101", "01/02/2024",
        "Jan 1 2024", "jan 1, 2024", "1 January 2024", "1 January 2024 10:00", "March 2024",
        "Januar 1 2024", "1. März 2024", "1 janvier 2024", "1 mai 2024",
        "2024-01-01 00:00:00Z", "2024-01-01T00:00:00+02:00", "2024-01-01T00:00:00-00:00",
        "2024-01-01T00:00:00.12345678Z", "2024-13-45T00:00:00Z", "2024-02-30", "2024-02-30T00:00:00",
        "24-01-01", "2024-W01", "20240101T000000Z", "today", "01.23.45.67.89", "1,5",
    };

    [Theory]
    [MemberData(nameof(NotAdmittedOnAnyDateColumn))]
    public void Value_not_in_the_column_form_is_refused_on_every_date_behaviour(string value)
    {
        foreach (var column in new[] { "createdon", "birthdate", "tzi" })
        {
            var act = () => Check($"{column} >= '{value}'");

            var ex = act.Should().Throw<PpdsException>($"'{value}' on {column}").Which;
            ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
            ex.UserMessage.Should().Contain($"date and time column '{column}'").And.Contain($"'{value}'")
                .And.Contain("the schema file was not written");
        }
    }

    [Theory]
    [MemberData(nameof(NotAdmittedOnAnyDateColumn))]
    public void Same_text_on_a_text_column_is_stored_as_typed(string value)
    {
        foreach (var column in new[] { "name", "accountnumber", "telephone1", "description" })
        {
            var filter = $"{column} = '{value}'";
            var stored = FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

            var act = () => FilterTranspiler.CheckColumns("account", stored, Columns);

            act.Should().NotThrow($"'{value}' on the text column {column}");
            stored.Should().Contain($"value=\"{value}\"");
        }
    }

    [Theory]
    // User local: an instant in UTC
    [InlineData("createdon >= '2024-01-02T00:00:00Z'")]
    [InlineData("createdon < '2024-01-02T23:59:59.5Z'")]
    [InlineData("createdon = '2024-01-02T00:00:00.1234567Z'")]
    [InlineData("createdon BETWEEN '2024-01-01T00:00:00Z' AND '2024-02-01T00:00:00Z'")]
    [InlineData("createdon IN ('2024-01-01T00:00:00Z', '2024-02-01T00:00:00Z')")]
    [InlineData("NOT (createdon <> '2024-01-02T00:00:00Z')")]
    // Date only: a calendar date
    [InlineData("birthdate = '2024-01-02'")]
    [InlineData("birthdate NOT BETWEEN '2024-01-01' AND '2024-12-31'")]
    // Time-zone independent: a date and time as entered
    [InlineData("tzi >= '2024-01-02T08:30:00'")]
    [InlineData("tzi < '2024-01-02T08:30:00.25'")]
    // Null tests on any date column, including one whose behaviour is unknown
    [InlineData("createdon IS NULL")]
    [InlineData("nobehaviour IS NOT NULL")]
    public void Admitted_date_form_is_stored_exactly(string filter)
    {
        var stored = FilterTranspiler.TranspileToFetchXmlFilter("account", filter);

        var act = () => FilterTranspiler.CheckColumns("account", stored, Columns);

        act.Should().NotThrow();
    }

    [Theory]
    // Each behaviour's form is refused on the others
    [InlineData("createdon >= '2024-01-02'", "a UTC date and time")]
    [InlineData("createdon >= '2024-01-02T00:00:00'", "a UTC date and time")]
    [InlineData("birthdate = '2024-01-02T00:00:00Z'", "a date, yyyy-MM-dd")]
    [InlineData("birthdate = '2024-01-02T00:00:00'", "a date, yyyy-MM-dd")]
    [InlineData("tzi >= '2024-01-02T00:00:00Z'", "a date and time without a zone")]
    [InlineData("tzi >= '2024-01-02'", "a date and time without a zone")]
    // One bad value in a list or a range
    [InlineData("createdon IN ('2024-01-01T00:00:00Z', '2024-01')", "'2024-01'")]
    [InlineData("createdon BETWEEN '2024-01-01T00:00:00Z' AND '2024-02-01'", "'2024-02-01'")]
    [InlineData("name = 'x' OR createdon > '10:00'", "'10:00'")]
    // A number on a date column
    [InlineData("createdon > 2024", "'2024'")]
    public void Value_in_another_form_is_refused_with_the_column_form(string filter, string expected)
    {
        var act = () => Check(filter);

        act.Should().Throw<PpdsException>().Which.UserMessage.Should().Contain(expected);
    }

    [Theory]
    [InlineData("birthdate = '2024'")]
    [InlineData("tzi = '2024'")]
    public void Refusal_on_a_column_without_time_zone_does_not_advise_UTC(string filter)
    {
        var act = () => Check(filter);

        act.Should().Throw<PpdsException>().Which.UserMessage.Should().NotContain("UTC");
    }

    [Fact]
    public void Like_on_a_date_column_is_refused()
    {
        var act = () => Check("createdon LIKE '2024%'");

        act.Should().Throw<PpdsException>().Which.UserMessage
            .Should().Contain("uses LIKE on the date and time column 'createdon'");
    }

    [Fact]
    public void Value_on_a_date_column_of_unknown_behaviour_is_refused()
    {
        var act = () => Check("nobehaviour = '2024-01-02T00:00:00Z'");

        act.Should().Throw<PpdsException>().Which.UserMessage
            .Should().Contain("date behaviour ('none') is not one PPDS knows");
    }

    [Theory]
    [InlineData("nosuchcolumn = 1", "nosuchcolumn")]
    [InlineData("name = 'x' AND NOT (nosuchcolumn IS NULL)", "nosuchcolumn")]
    [InlineData("statecode IN (0, 1) OR createdby = 'x'", "createdby")]
    public void Column_the_table_does_not_have_is_refused_by_name(string filter, string column)
    {
        var act = () => Check(filter);

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        ex.UserMessage.Should().Contain($"names the column '{column}', which the table does not have");
    }

    /// <summary>
    /// Number columns are not checked by type in this change: the value is stored as typed (follow-up).
    /// </summary>
    [Theory]
    [InlineData("numberofemployees = '1,5'")]
    [InlineData("revenue > '1.5'")]
    [InlineData("statecode = 0")]
    public void Values_on_other_columns_are_stored_as_typed(string filter)
    {
        var act = () => Check(filter);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task CheckColumnsAsync_reads_each_filtered_table_and_refuses_a_bad_value()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>())).ReturnsAsync(Columns);
        var filters = new Dictionary<string, string>
        {
            ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "createdon >= '2024-01'"),
        };

        var act = () => FilterTranspiler.CheckColumnsAsync(metadata.Object, filters, CancellationToken.None);

        (await act.Should().ThrowAsync<PpdsException>()).Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        metadata.Verify(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckColumnsAsync_reports_a_failed_metadata_read_without_admitting_the_filter()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        var filters = new Dictionary<string, string>
        {
            ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "statecode = 0"),
        };

        var act = () => FilterTranspiler.CheckColumnsAsync(metadata.Object, filters, CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<PpdsException>()).Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Query.ExecutionFailed);
        ex.UserMessage.Should().Contain("cannot be checked");
    }

    [Fact]
    public async Task CheckColumnsAsync_admits_good_filters()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Columns);
        var filters = new Dictionary<string, string>
        {
            ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "accountnumber = '20240101'"),
            ["contact"] = FilterTranspiler.TranspileToFetchXmlFilter("contact", "createdon >= '2024-01-01T00:00:00Z'"),
        };

        var act = () => FilterTranspiler.CheckColumnsAsync(metadata.Object, filters, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}
