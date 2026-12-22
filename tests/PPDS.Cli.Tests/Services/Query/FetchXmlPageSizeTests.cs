using PPDS.Cli.Services.Query;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query;

[Trait("Category", "Unit")]
public class FetchXmlPageSizeTests
{
    [Theory]
    [InlineData("<fetch><entity name=\"a\" /></fetch>", "<fetch count=\"100\"><entity name=\"a\" /></fetch>")]
    [InlineData("<fetch distinct='true' returntotalrecordcount='true'><entity name='a' /></fetch>",
        "<fetch count=\"100\" distinct='true' returntotalrecordcount='true'><entity name='a' /></fetch>")]
    [InlineData("<fetch><entity name='a'><attribute name='b' alias='top=' /></entity></fetch>",
        "<fetch count=\"100\"><entity name='a'><attribute name='b' alias='top=' /></entity></fetch>")]
    public void AQueryWithoutItsOwnLimit_GetsAPageSize(string fetchXml, string expected)
        => Assert.Equal(expected, FetchXmlPageSize.ApplyDefault(fetchXml, 100));

    [Theory]
    [InlineData("<fetch page='2'><entity name='a' /></fetch>", true)]
    [InlineData("<fetch count='5' paging-cookie='x'><entity name='a' /></fetch>", true)]
    [InlineData("<!-- <fetch page='2'> --><fetch count='5'><entity name='a'><attribute name='page' /></entity></fetch>", false)]
    [InlineData("not FetchXML", false)]
    public void AQueryThatNamesItsPage_IsRecognised(string fetchXml, bool expected)
        => Assert.Equal(expected, FetchXmlPageSize.NamesItsOwnPage(fetchXml));

    /// <summary>Dataverse refuses <c>top</c> together with <c>count</c>.</summary>
    [Theory]
    [InlineData("<fetch top=\"5\"><entity name=\"a\" /></fetch>")]
    [InlineData("<fetch version='1.0'\n top = '5'><entity name='a' /></fetch>")]
    [InlineData("<fetch count='5' page='2'><entity name='a' /></fetch>")]
    [InlineData("not FetchXML")]
    public void AQueryWithItsOwnLimit_StaysAsWritten(string fetchXml)
        => Assert.Equal(fetchXml, FetchXmlPageSize.ApplyDefault(fetchXml, 100));
}
