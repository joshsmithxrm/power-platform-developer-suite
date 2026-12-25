using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure.Errors;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Errors;

/// <summary>
/// #2621: for a table that does not exist, Dataverse's text names an empty id. The message is PPDS's own; the error code and
/// the exit code stay until the next major version (docs/VERSIONING.md 3.6).
/// </summary>
[Trait("Category", "Unit")]
public sealed class UnknownTableMessageTests
{
    private const string Expected = "Table 'ppds_nosuch' does not exist in this environment. Use the logical name of a table.";

    [Fact]
    public void ATableThatDoesNotExist_IsNamed_WithoutTheEmptyId()
    {
        var fault = Fault("Could not find an entity with name ppds_nosuch and id 00000000-0000-0000-0000-000000000000.");

        // The CLI, then the daemon, which passes the reason on.
        var (error, exit) = ExceptionMapper.MapWithExitCode(fault);
        Assert.Equal(Expected, error.Message);
        Assert.Equal(Expected, DataverseRefusal.Reason(fault));
        Assert.Equal(ErrorCodes.External.DataverseRefused, error.Code);
        Assert.Equal(ExitCodes.Failure, exit);
    }

    [Theory]
    [InlineData("Could not find an entity with name ppds_nosuch and id 11111111-1111-1111-1111-111111111111.")]
    [InlineData("sample refusal")]
    public void AnotherRefusal_KeepsDataversesText(string text)
        => Assert.Equal(text, ExceptionMapper.Map(Fault(text)).Message);

    private static FaultException<OrganizationServiceFault> Fault(string text)
        => new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040217), Message = text }, new FaultReason(text));
}
