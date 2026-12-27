using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>What the Dataverse SDK says about a failed read-back can hold a secret, so it stays out of every message.</summary>
[Trait("Category", "Unit")]
public sealed class MetadataSdkDiagnosticPrivacyProbeTests
{
    private const string SecretSentinel = "PPDS_SYNTHETIC_NOT_A_CREDENTIAL";
    private const string BearerSentinel = "PPDS_SYNTHETIC_NOT_A_TOKEN";

    [Theory]
    [InlineData("ClientSecret")]
    [InlineData("Bearer")]
    public async Task AFailedColourReadBack_KeepsTheRawTextInTheCause(string payloadKind)
    {
        using var cancellation = new CancellationTokenSource();
        var sdk = new SdkProbe("global-color-read", Payload(payloadKind), cancellation.Token);

        // The read-back runs after the committed insert (AC-146): MetadataAuthoring.WriteNotConfirmed wrapping the service's coded
        // read failure, whose cause is the raw SDK exception.
        var error = await Assert.ThrowsAsync<PpdsException>(() => InvokeAsync(sdk, cancellation.Token));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, error.ErrorCode);
        var readFailure = Assert.IsType<PpdsException>(error.InnerException);
        Assert.Equal(MetadataErrorCodes.SdkOperationFailed, readFailure.ErrorCode);
        Assert.Same(sdk.Original, readFailure.InnerException);
        Assert.DoesNotContain(Sentinel(payloadKind), error.UserMessage);
        Assert.DoesNotContain(Sentinel(payloadKind), readFailure.UserMessage);
        var mapped = ExceptionMapper.MapWithExitCode(error);
        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, mapped.Error.Code);
        Assert.Equal(ExitCodes.Incomplete, mapped.ExitCode);
        Assert.DoesNotContain(Sentinel(payloadKind), mapped.Error.Message);
        sdk.AssertComplete();
    }

    [Fact]
    public void TheErrorMapper_RedactsKnownForms_ButNotASecretInASentence()
    {
        // Why the service must not copy the raw text: the mapper alone does not remove every secret from it.
        var key = ExceptionMapper.Map(new PpdsException("Synthetic.Code", Payload("ClientSecret")));
        Assert.DoesNotContain(SecretSentinel, key.Message);
        Assert.Contains("***REDACTED***", key.Message);
        var bearer = ExceptionMapper.Map(new PpdsException("Synthetic.Code", Payload("Bearer")));
        Assert.DoesNotContain(BearerSentinel, bearer.Message);
        var sentence = ExceptionMapper.Map(new PpdsException("Synthetic.Code", "The value " + SecretSentinel + " was refused."));
        Assert.Contains(SecretSentinel, sentence.Message);
    }

    private static Task<int> InvokeAsync(SdkProbe sdk, CancellationToken token) => sdk.Service.AddOptionValueAsync(new AddOptionValueRequest
    {
        SolutionUniqueName = "FixtureSolution", OptionSetName = "fixture_choice", Label = "Changed", Value = 77,
        Description = "Description", Color = "#123456"
    }, token);

    private static string Payload(string kind) => kind switch
    {
        "ClientSecret" => "ClientSecret=" + SecretSentinel + "; synthetic SDK diagnostic",
        "Bearer" => "Bearer " + BearerSentinel,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string Sentinel(string kind) => kind == "ClientSecret" ? SecretSentinel : BearerSentinel;

    private sealed class SdkProbe
    {
        private readonly string _stage;
        private readonly CancellationToken _token;
        private readonly Mock<IDataverseConnectionPool> _pool = new(MockBehavior.Strict);
        private readonly Mock<IShakedownGuard> _guard = new(MockBehavior.Strict);
        private readonly List<Mock<IPooledClient>> _leases = [];
        private readonly List<string> _calls = [];
        private int _disposed;
        public InvalidOperationException Original { get; }
        public DataverseMetadataAuthoringService Service { get; }

        public SdkProbe(string stage, string message, CancellationToken token)
        {
            _stage = stage;
            _token = token;
            Original = new InvalidOperationException(message);
            _guard.Setup(g => g.EnsureCanMutate("metadata.option.add"));
            _pool.Setup(p => p.GetClientAsync(null, null, token)).ReturnsAsync(() =>
            {
                var lease = new Mock<IPooledClient>(MockBehavior.Strict);
                _leases.Add(lease);
                lease.Setup(c => c.DisposeAsync()).Returns(() =>
                {
                    _disposed++;
                    return ValueTask.CompletedTask;
                });
                lease.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), token))
                    .Returns<OrganizationRequest, CancellationToken>((request, receivedToken) =>
                    {
                        Assert.Equal(token, receivedToken);
                        var current = request switch
                        {
                            InsertOptionValueRequest => "insert",
                            RetrieveOptionSetRequest => "global-color-read",
                            _ => throw new InvalidOperationException("Unexpected synthetic SDK request")
                        };
                        _calls.Add(current);
                        if (current == stage) return Task.FromException<OrganizationResponse>(Original);
                        if (request is InsertOptionValueRequest)
                            return Task.FromResult<OrganizationResponse>(new InsertOptionValueResponse
                            {
                                Results = new ParameterCollection { ["NewOptionValue"] = 77 }
                            });
                        Assert.IsType<RetrieveOptionSetRequest>(request);
                        var options = new OptionSetMetadata { Name = "fixture_choice" };
                        options.Options.Add(new OptionMetadata(new Label("Changed", 1033), 77));
                        return Task.FromResult<OrganizationResponse>(new RetrieveOptionSetResponse
                        {
                            Results = new ParameterCollection { ["OptionSetMetadata"] = options }
                        });
                    });
                return lease.Object;
            });
            Service = new DataverseMetadataAuthoringService(_pool.Object, new SchemaValidator(), _guard.Object, baseLanguage: new FixedOrganizationBaseLanguage(1033));
        }

        public void AssertComplete()
        {
            string[] expected = _stage switch
            {
                "insert" => ["insert"],
                "global-color-read" => ["insert", "global-color-read"],
                _ => throw new InvalidOperationException("Unexpected synthetic stage")
            };
            Assert.Equal(expected, _calls);
            Assert.Equal(expected.Length, _leases.Count);
            Assert.Equal(expected.Length, _disposed);
            _pool.Verify(p => p.GetClientAsync(null, null, _token), Times.Exactly(expected.Length));
            _pool.VerifyNoOtherCalls();
            _guard.Verify(g => g.EnsureCanMutate("metadata.option.add"), Times.Once);
            _guard.VerifyNoOtherCalls();
            foreach (var lease in _leases)
            {
                lease.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), _token), Times.Once);
                lease.Verify(c => c.DisposeAsync(), Times.Once);
                lease.VerifyNoOtherCalls();
            }
        }
    }
}
