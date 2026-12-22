using System.ServiceModel;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Commands.Forms;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Tests.Services.Forms;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Forms;

/// <summary>
/// #1654: the explicit --solution / --publish step of the CLI form writers fails with
/// Forms.SolutionAssociationFailed / Forms.PublicationFailed, whose message says whether the form XML was written,
/// never with Forms.InvalidFormXml (which means nothing was written). The requests sent are unchanged.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
[Trait("AC", "AC-80")]
public sealed class FormSideEffectErrorCodeCommandTests
{
    // Synthetic organisation-service faults; no real service is contacted. The server's fault text is included in the
    // message as returned, so a GUID in it (as privilege faults typically carry) reaches the user: the tests check only
    // that PPDS's own text adds no GUID or stack trace, and that the server text is passed through verbatim.
    private const string UnknownSolutionText = "No solution named 'fixture_solution' exists.";
    private const string PublishFaultText = "Principal user (Id=1b2c3d4e-0000-4000-8000-00000000abcd) is missing prvPublishCustomization privilege.";

    private static Exception UnknownSolutionFault() => new FaultException<OrganizationServiceFault>(
        new OrganizationServiceFault { Message = UnknownSolutionText }, new FaultReason(UnknownSolutionText));

    private static Exception PublishFault() => new FaultException<OrganizationServiceFault>(
        new OrganizationServiceFault { Message = PublishFaultText }, new FaultReason(PublishFaultText));

    [Fact]
    public async Task AddField_UnknownSolution_IsSolutionAssociationFailed_AfterTheWrite_AndPublicationNotAttempted()
    {
        ContributorFormHarness? h = null;
        var (exit, stdout, _) = await Run(ct => h = new ContributorFormHarness(ct) { AllowExplicitSideEffects = true, FailSolutionWith = UnknownSolutionFault },
            ["--section", "General", "--field", ContributorFormFixture.Priority, "--solution", "fixture_solution", "--publish"]);

        var (code, message) = Error(stdout);
        Assert.Equal(FormErrorCodes.SolutionAssociationFailed, code);
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("The form XML was written", message);
        Assert.Contains("fixture_solution", message);
        Assert.Contains("Publication was not attempted.", message);
        AssertOwnTextHasNoGuidOrStackTrace(message, UnknownSolutionText);
        Assert.Single(h!.Writes);
        Assert.Equal(1, h.SolutionRequests);
        Assert.Equal(0, h.PublishRequests);
        Assert.Equal(new[] { "read-unpublished", "read-version", "read-unpublished", "read-version", "check-draft-version", "update-attempt", "explicit-solution-request" }, Requests(h));
    }

    [Fact]
    public async Task AddField_PublicationFailure_IsPublicationFailed_AndSaysTheXmlWasWrittenAndAssociated()
    {
        ContributorFormHarness? h = null;
        var (exit, stdout, _) = await Run(ct => h = new ContributorFormHarness(ct) { AllowExplicitSideEffects = true, FailPublishWith = PublishFault },
            ["--section", "General", "--field", ContributorFormFixture.Priority, "--solution", "fixture_solution", "--publish"]);

        var (code, message) = Error(stdout);
        Assert.Equal(FormErrorCodes.PublicationFailed, code);
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("The form XML was written and the form was added to solution 'fixture_solution'", message);
        Assert.Contains("publishing table 'account' then failed: " + PublishFaultText, message);
        AssertOwnTextHasNoGuidOrStackTrace(message, PublishFaultText);
        Assert.Single(h!.Writes);
        Assert.Equal(new[] { "read-unpublished", "read-version", "read-unpublished", "read-version", "check-draft-version", "update-attempt", "explicit-solution-request", "explicit-publication-request" }, Requests(h));
    }

    [Fact]
    public async Task AddField_AlreadyPresent_PublicationFailure_SaysNothingWasWritten()
    {
        ContributorFormHarness? h = null;
        var (exit, stdout, _) = await Run(ct => h = new ContributorFormHarness(ct) { AllowExplicitSideEffects = true, FailPublishWith = PublishFault },
            ["--section", "General", "--field", "name", "--publish"]);

        var (code, message) = Error(stdout);
        Assert.Equal(FormErrorCodes.PublicationFailed, code);
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("The form XML needed no change and was not written", message);
        AssertOwnTextHasNoGuidOrStackTrace(message, PublishFaultText);
        Assert.Empty(h!.Writes);
        Assert.Equal(new[] { "read-unpublished", "read-version", "read-unpublished", "explicit-publication-request" }, Requests(h));
    }

    [Fact]
    public async Task AddField_SolutionAndPublishSucceed_SendsTheSameRequestsInTheSameOrder()
    {
        // Pins the request sequence the change must not alter: read, update, association, publication, one lease each.
        ContributorFormHarness? h = null;
        var (exit, _, stderr) = await Run(ct => h = new ContributorFormHarness(ct) { AllowExplicitSideEffects = true },
            ["--section", "General", "--field", ContributorFormFixture.Priority, "--solution", "fixture_solution", "--publish"]);

        Assert.True(exit == ExitCodes.Success, stderr);
        Assert.Equal(new[] { "read-unpublished", "read-version", "read-unpublished", "read-version", "check-draft-version", "update-attempt", "explicit-solution-request", "explicit-publication-request" }, Requests(h!));
        h!.AssertIsolation();
    }

    [Fact]
    public async Task ReorderStrict_Unchanged_UnknownSolution_IsSolutionAssociationFailed_NotInvalidFormXml()
    {
        // The field-layout writers share the same side-effect step.
        using var cancellation = new CancellationTokenSource();
        var h = new ContributorFormHarness(cancellation.Token) { AllowExplicitSideEffects = true, FailSolutionWith = UnknownSolutionFault };
        var error = await Assert.ThrowsAsync<PpdsException>(() => h.Service.ReorderFieldsStrictAsync(
            new("account", "Fixture", "General", ["name"], "fixture_solution"), ct: cancellation.Token));

        Assert.Equal(FormErrorCodes.SolutionAssociationFailed, error.ErrorCode);
        Assert.Equal(ExitCodes.Failure, ExceptionMapper.ToExitCode(error));
        Assert.Contains("The form XML needed no change and was not written", error.UserMessage);
        Assert.DoesNotContain("Publication was not attempted", error.UserMessage);
        AssertOwnTextHasNoGuidOrStackTrace(error.UserMessage, UnknownSolutionText);
        Assert.Empty(h.Writes);
        Assert.Equal(new[] { "read-unpublished", "read-version", "read-unpublished", "explicit-solution-request" }, Requests(h));
    }

    private static string[] Requests(ContributorFormHarness h) => h.Journal
        .Where(e => e is "read-unpublished" or "read-version" or "check-draft-version" or "update-attempt" or "explicit-solution-request" or "explicit-publication-request").ToArray();

    private static (string Code, string Message) Error(string stdout)
    {
        using var doc = JsonDocument.Parse(stdout);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        var error = doc.RootElement.GetProperty("error");
        return (error.GetProperty("code").GetString()!, error.GetProperty("message").GetString()!);
    }

    /// <summary>The server's fault text is passed through as returned; the text PPDS adds around it has no GUID or stack trace.</summary>
    private static void AssertOwnTextHasNoGuidOrStackTrace(string message, string serverText)
    {
        Assert.Contains(serverText, message);
        var own = message.Replace(serverText, string.Empty, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", own);
        Assert.DoesNotContain("   at ", message);
    }

    private static async Task<(int Exit, string Out, string Error)> Run(Func<CancellationToken, ContributorFormHarness> harness, string[] args)
    {
        var command = AddFieldCommand.Create((_, _, _, ct) => Task.FromResult(harness(ct).CreateTextProvider()));
        var previousOut = Console.Out; var previousError = Console.Error;
        using var stdout = new StringWriter(); using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout); Console.SetError(stderr);
            var all = new List<string> { "--entity", "account", "--form", "Fixture" };
            all.AddRange(args);
            all.AddRange(["--confirm-env", "https://forms.example.test", "--output-format", "Json"]);
            var parsed = command.Parse(all.ToArray());
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
    }
}
