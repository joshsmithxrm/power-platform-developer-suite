using FluentAssertions;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

public class SchemaCommandTests
{
    #region Command Structure

    [Fact]
    public void Create_HasFilterOption()
    {
        var command = SchemaCommand.Create();

        var option = command.Options.FirstOrDefault(o => o.Name == "--filter");
        option.Should().NotBeNull();
        option!.Required.Should().BeFalse();
    }

    #endregion

    #region ParseAndTranspileFilters

    [Fact]
    public void Create_ProfileOption_DoesNotOfferAList()
    {
        var profile = SchemaCommand.Create().Options.Single(o => o.Name == "--profile");

        Assert.Contains("-p", profile.Aliases);
        Assert.DoesNotContain("comma", profile.Description);
    }

    [Fact]
    public void ParseAndTranspileFilters_ValidFilter_ReturnsDictionary()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:statecode = 0" }, entitySet, writer.Object);

        result.Should().NotBeNull();
        result.Should().ContainKey("account");
        result!["account"].Should().Contain("statecode");
    }

    [Fact]
    public void ParseAndTranspileFilters_MultipleFilters_ReturnsDictionaryWithAll()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account", "contact" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:statecode = 0", "contact:createdon > '2024-01-01T00:00:00Z'" },
            entitySet, writer.Object);

        result.Should().NotBeNull();
        result.Should().HaveCount(2);
        result.Should().ContainKey("account");
        result.Should().ContainKey("contact");
    }

    [Fact]
    public void ParseAndTranspileFilters_MissingColon_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "statecode = 0" }, entitySet, writer.Object);

        result.Should().BeNull();
        writer.Verify(w => w.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue)), Times.Once);
    }

    [Fact]
    public void ParseAndTranspileFilters_EntityNotInList_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "contact:statecode = 0" }, entitySet, writer.Object);

        result.Should().BeNull();
        writer.Verify(w => w.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue)), Times.Once);
    }

    [Fact]
    public void ParseAndTranspileFilters_InvalidExpression_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:NOT VALID %%%" }, entitySet, writer.Object);

        result.Should().BeNull();
        writer.Verify(w => w.WriteError(It.IsAny<StructuredError>()), Times.Once);
    }

    [Fact]
    public void ParseAndTranspileFilters_EmptyExpression_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:" }, entitySet, writer.Object);

        result.Should().BeNull();
    }

    [Fact]
    public void ParseAndTranspileFilters_EmptyEntityName_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { ":statecode = 0" }, entitySet, writer.Object);

        result.Should().BeNull();
    }

    [Fact]
    public void ParseAndTranspileFilters_CaseInsensitiveEntityMatch()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:statecode = 0" }, entitySet, writer.Object);

        result.Should().NotBeNull();
    }

    [Fact]
    public void ParseAndTranspileFilters_DuplicateEntity_ReturnsNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:statecode = 0", "account:name LIKE '%test%'" },
            entitySet, writer.Object);

        result.Should().BeNull();
        writer.Verify(w => w.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue &&
            e.Message.Contains("Duplicate"))), Times.Once);
    }

    /// <summary>
    /// The issue's examples (#1923): a filter with a part that cannot be stored exactly is refused, naming the part,
    /// before the command connects or writes the schema file; before, the part was dropped or the NOT lost.
    /// </summary>
    [Theory]
    [InlineData("account:statecode = 0 AND UPPER(name) = 'X'", "UPPER(name) = 'X'")]
    [InlineData("account:statecode = 0 AND 1 = 0", "1 = 0")]
    [InlineData("account:statecode = 0 OR LEN(name) = 3", "LEN(name) = 3")]
    public void ParseAndTranspileFilters_UntranslatablePart_IsRefusedAndNamed(string filter, string part)
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(new[] { filter }, entitySet, writer.Object);

        result.Should().BeNull();
        writer.Verify(w => w.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue &&
            e.Target == "--filter" &&
            e.Message.Contains(part) &&
            e.Message.Contains("cannot be stored exactly"))), Times.Once);
    }

    [Fact]
    public void ParseAndTranspileFilters_Not_IsKept()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:NOT (statecode = 0)" }, entitySet, writer.Object);

        result.Should().NotBeNull();
        result!["account"].Should().Be(
            "<filter type=\"and\"><condition attribute=\"statecode\" operator=\"ne\" value=\"0\" />" +
            "<condition attribute=\"statecode\" operator=\"not-null\" /></filter>");
    }

    [Fact]
    public void ParseAndTranspileFilters_NotEqual_IsPairedWithNotNull()
    {
        var entitySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "account" };
        var writer = new Mock<IOutputWriter>();

        var result = SchemaCommand.ParseAndTranspileFilters(
            new[] { "account:name <> 'x'" }, entitySet, writer.Object);

        result.Should().NotBeNull();
        result!["account"].Should().Be(
            "<filter type=\"and\"><condition attribute=\"name\" operator=\"ne\" value=\"x\" />" +
            "<condition attribute=\"name\" operator=\"not-null\" /></filter>");
    }

    #endregion
}
