using System;
using System.Data.SqlTypes;
using System.Globalization;
using FluentAssertions;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Query.Execution;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>Results and errors of the Dataverse SQL (TDS) endpoint, in the forms recorded live on #1799.</summary>
[Trait("Category", "Unit")]
public class TdsResultTests
{
    [Theory]
    [InlineData("name,revenue", "name,revenue")]
    [InlineData("name,name", "name,name_2")]
    [InlineData("name,NAME,name", "name,NAME_2,name_3")]
    [InlineData("name,name,name_2", "name,name_3,name_2")]
    [InlineData(",total,", "column1,total,column3")]
    [InlineData(",column1", "column1_2,column1")]
    public void EveryColumn_GetsANameOfItsOwn(string names, string expected)
    {
        TdsQueryExecutor.GetUniqueColumnNames(names.Split(',')).Should().Equal(expected.Split(','));
    }

    [Theory]
    [InlineData("1.10000000000000000", "1.1")]
    [InlineData("100.00000000000000000", "100")]
    [InlineData("0.00000000000000000", "0")]
    [InlineData("-2.50000000000000000", "-2.5")]
    [InlineData("900000000000000.25000000000000000", "900000000000000.25")]
    public void ADecimal_LosesItsPaddingAndNothingElse(string sent, string expected)
    {
        TdsQueryExecutor.ReadDecimal(SqlDecimal.Parse(sent))
            .Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ADecimalWithMoreDigitsThanDotNetHolds_IsReturnedExactlyAsText()
    {
        const string sent = "123456789012345678901.12345678901234567";

        TdsQueryExecutor.ReadDecimal(SqlDecimal.Parse(sent)).Should().Be(sent);
    }

    [Fact]
    public void SmallIntegers_StayNumbers()
    {
        TdsQueryExecutor.MapSqlValue((short)7).Value.Should().Be(7);
        TdsQueryExecutor.MapSqlValue((byte)7).Value.Should().Be(7);
        TdsQueryExecutor.MapClrTypeToColumnType(typeof(short)).Should().Be(QueryColumnType.Integer);
    }

    private const string Refusal =
        "{\"Message\":\"Invalid column name 'nosuchcolumn'.\"}\r\nRequestId: TDS;00000000-0000-0000-0000-000000000001;6\r\nTime: 2026-12-22T01:36:28.7777767Z";

    [Fact]
    public void ARefusedQuery_SaysWhyWithoutTheRequestDetails()
    {
        var ex = TdsError.Create(40000, Refusal, connecting: false);

        ex.ErrorCode.Should().Be(QueryErrorCode.ExecutionFailed);
        ex.Message.Should().Be("Dataverse did not run the query: Invalid column name 'nosuchcolumn'.");
    }

    [Theory]
    [InlineData(40000, "{\"Message\":\"The TDS endpoint is disabled.\"}", false)]
    [InlineData(10060, "A network-related error occurred", true)]
    public void AnEndpointThatCannotBeReached_IsAConnectionFailure(int number, string message, bool connecting)
    {
        var ex = TdsError.Create(number, message, connecting);

        ex.ErrorCode.Should().Be(QueryErrorCode.TdsConnectionFailed);
        ex.Message.Should().Contain("Enable TDS endpoint").And.Contain("FetchXML queries still work");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMissingPrivilege_NamesThePrivilege(bool connecting)
    {
        var ex = TdsError.Create(
            40000, "Attempted to perform an unauthorized operation. User misses prvAllowTDSAccess privilege", connecting);

        ex.ErrorCode.Should().Be(QueryErrorCode.TdsConnectionFailed);
        ex.Message.Should().Contain("Allow user to access TDS endpoint");
    }

    [Fact]
    public void ATimeout_SaysTheQueryTookTooLong()
    {
        var ex = TdsError.Create(-2, "Execution Timeout Expired.", connecting: false);

        ex.ErrorCode.Should().Be(QueryErrorCode.ExecutionFailed);
        ex.Message.Should().Contain("took too long");
    }

    [Theory]
    [InlineData("", "no reason was given.")]
    [InlineData("{not json", "{not json.")]
    [InlineData("{\"Other\":1}", "{\"Other\":1}.")]
    public void AnUnknownErrorForm_IsKeptAsReported(string message, string expected)
    {
        TdsError.ReadText(message).Should().Be(expected);
    }
}
