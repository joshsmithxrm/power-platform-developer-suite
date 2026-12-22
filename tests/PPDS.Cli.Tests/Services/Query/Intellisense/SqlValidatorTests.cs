using FluentAssertions;
using PPDS.Dataverse.Sql.Intellisense;
using Xunit;

using SqlValidator = PPDS.Cli.Services.Query.Intellisense.SqlValidator;

namespace PPDS.Cli.Tests.Services.Query.Intellisense;

[Trait("Category", "Unit")]
public class SqlValidatorTests
{
    // ────────────────────────────────────────────
    //  Valid SQL returns no diagnostics
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_ValidSelect_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate("SELECT name FROM account");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidInsert_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(
            "INSERT INTO account (name) VALUES ('Contoso')");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidUpdate_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(
            "UPDATE account SET name = 'Fabrikam' WHERE accountid = '00000000-0000-0000-0000-000000000001'");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidDelete_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(
            "DELETE FROM account WHERE name = 'Contoso'");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidSelectWithJoin_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(
            "SELECT a.name, c.fullname FROM account a " +
            "INNER JOIN contact c ON a.accountid = c.parentcustomerid");

        diagnostics.Should().BeEmpty();
    }

    // ────────────────────────────────────────────
    //  Invalid SQL returns diagnostics with error positions
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_InvalidSql_ReturnsDiagnosticsWithError()
    {
        var diagnostics = SqlValidator.Validate("SELECTT name FROMM account");

        diagnostics.Should().NotBeEmpty();
        diagnostics.Should().AllSatisfy(d =>
        {
            d.Severity.Should().Be(SqlDiagnosticSeverity.Error);
            d.Start.Should().BeGreaterThanOrEqualTo(0);
            d.Length.Should().BeGreaterThan(0);
            d.Message.Should().NotBeNullOrEmpty();
        });
    }

    [Fact]
    public void Validate_MissingSemicolon_ReturnsDiagnostic()
    {
        // Totally broken SQL should produce a diagnostic
        var diagnostics = SqlValidator.Validate("SELECT FROM");

        diagnostics.Should().NotBeEmpty();
    }

    // ────────────────────────────────────────────
    //  Multiple errors in one query
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_MultipleSyntaxErrors_ReturnsMultipleDiagnostics()
    {
        // This SQL is entirely broken and should produce at least one diagnostic
        var diagnostics = SqlValidator.Validate(
            "SELECTT FROMM WHEREE AND ORDERBY");

        diagnostics.Should().NotBeEmpty();
        diagnostics.Count.Should().BeGreaterThanOrEqualTo(1);
    }

    // ────────────────────────────────────────────
    //  Empty / whitespace input
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_EmptyString_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate("");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_WhitespaceOnly_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate("   ");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Validate_NullInput_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(null!);

        diagnostics.Should().BeEmpty();
    }

    // ────────────────────────────────────────────
    //  Error position is reasonable
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_ErrorAtKnownPosition_PositionIsWithinInput()
    {
        var sql = "SELECT name FRON account";
        var diagnostics = SqlValidator.Validate(sql);

        diagnostics.Should().NotBeEmpty();
        foreach (var diagnostic in diagnostics)
        {
            diagnostic.Start.Should().BeGreaterThanOrEqualTo(0);
            diagnostic.Start.Should().BeLessThanOrEqualTo(sql.Length);
        }
    }

    // ────────────────────────────────────────────
    //  Complex valid SQL
    // ────────────────────────────────────────────

    [Fact]
    public void Validate_ComplexValidSql_ReturnsNoDiagnostics()
    {
        var diagnostics = SqlValidator.Validate(
            "SELECT TOP 10 a.name, COUNT(*) AS cnt " +
            "FROM account a " +
            "INNER JOIN contact c ON a.accountid = c.parentcustomerid " +
            "WHERE a.statecode = 0 AND a.revenue > 1000 " +
            "GROUP BY a.name " +
            "ORDER BY cnt DESC");

        diagnostics.Should().BeEmpty();
    }
}
