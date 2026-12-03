using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Dialogs;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Query.Planning;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Screens;

/// <summary>
/// The SQL DML confirmation shows the statement that asked and runs that statement; a confirmed write cut off by
/// closing the tab is reported as possibly applied (#1733).
/// </summary>
[Collection(nameof(PPDS.Cli.Tests.Tui.Dialogs.TerminalGuiApplicationCollection))]
[Trait("Category", "TuiUnit")]
public sealed class SqlDmlConfirmationTests : IDisposable
{
    private const string Url = "https://contoso-dev.crm.dynamics.com";
    private const string OtherUrl = "https://fabrikam-dev.crm.dynamics.com";

    private readonly TempProfileStore _profiles = new();
    private readonly string _tempDir;
    private readonly EnvironmentConfigStore _envConfig;
    private readonly ScriptedSqlQueryService _sql = new();
    private readonly MockServiceProviderFactory _factory;
    private readonly InteractiveSession _session;

    public SqlDmlConfirmationTests()
    {
        // The SQL screen needs a console driver to be built; keep the test's own synchronization context.
        var context = SynchronizationContext.Current;
        Terminal.Gui.Application.Init(new Terminal.Gui.FakeDriver());
        SynchronizationContext.SetSynchronizationContext(context);

        _tempDir = Path.Combine(Path.GetTempPath(), "ppds-1733-sql-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _envConfig = new EnvironmentConfigStore(Path.Combine(_tempDir, "environments.json"));
        _factory = new MockServiceProviderFactory(services =>
        {
            services.AddSingleton<ISqlQueryService>(_sql);
            return services;
        });
        _session = new InteractiveSession(null, _profiles.Store, _envConfig,
            new TuiStateStore(Path.Combine(_tempDir, "tui-state.json")), _factory);
        _session.UpdateDisplayedEnvironment(Url, "Contoso Dev");
    }

    public void Dispose()
    {
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _envConfig.Dispose();
        _profiles.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        Terminal.Gui.Application.Shutdown();
    }

    private sealed class RecordingPrompt : IWriteConfirmationPrompt
    {
        private readonly bool _confirm;
        public RecordingPrompt(bool confirm, bool acknowledge = true)
        {
            _confirm = confirm;
            Acknowledge = acknowledge;
        }
        public bool Acknowledge { get; set; }
        public Action? OnAsk { get; init; }
        public List<WriteConfirmationRequest> Requests { get; } = new();

        public Task<WriteConfirmationResult> AskAsync(WriteConfirmationRequest request)
        {
            Requests.Add(request);
            OnAsk?.Invoke();
            var model = new WriteConfirmationModel(request);
            if (_confirm)
            {
                model.Acknowledged = Acknowledge;
                model.Press(WriteConfirmationModel.ConfirmButtonIndex);
            }
            else
            {
                model.Press(model.DefaultButtonIndex);
            }
            return Task.FromResult(model.Result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmAndRunDml_ShowsStatementAndEnvironment_RunsThatStatementOnlyOnConfirm(bool confirm)
    {
        await _envConfig.SaveConfigAsync(Url, type: EnvironmentType.Production);
        var prompt = new RecordingPrompt(confirm);
        using var screen = new SqlQueryScreen(null, _session, Url, "Contoso Dev") { WriteConfirmationPrompt = prompt };
        const string statement = "DELETE FROM account WHERE name = 'x'";

        await screen.ConfirmAndRunDmlAsync(statement);

        var request = prompt.Requests.Single();
        request.Title.Should().Be("Confirm DML Operation");
        request.Details.Should().Contain("  " + statement);
        request.Target.DescribeEnvironment().Should().Be($"Contoso Dev ({Url})");
        request.Target.RequiresAcknowledgement.Should().BeTrue();
        string.Join("\n", request.Details!).Should().NotContain("--confirm");

        if (confirm)
        {
            var run = _sql.Requests.Should().ContainSingle().Subject;
            run.Sql.Should().Be(statement);
            run.DmlSafety!.IsConfirmed.Should().BeTrue();
        }
        else
        {
            _sql.Requests.Should().BeEmpty();
        }
    }

    /// <summary>Runs a script per call: throw, or cancel a token and throw, or return nothing.</summary>
    private sealed class ScriptedSqlQueryService : ISqlQueryService
    {
        public Func<SqlQueryRequest, Exception?> OnExecute { get; set; } = _ => null;
        public List<SqlQueryRequest> Requests { get; } = new();

        public string TranspileSql(string sql, int? topOverride = null) => "<fetch/>";

        public Task<SqlQueryResult> ExecuteAsync(SqlQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryPlanDescription> ExplainAsync(string sql, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueryPlanDescription { NodeType = "Mock", Description = "Mock" });

        public async IAsyncEnumerable<SqlQueryStreamChunk> ExecuteStreamingAsync(
            SqlQueryRequest request,
            int chunkSize = 100,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var ex = OnExecute(request);
            if (ex != null) throw ex;
            await Task.CompletedTask;
            yield break;
        }
    }

    [Fact]
    public async Task DmlConfirmationRequired_KeepsTheStatementThatAsked()
    {
        _sql.OnExecute = r => r.DmlSafety!.IsConfirmed
            ? null
            : new PpdsException(ErrorCodes.Query.DmlConfirmationRequired, "DML operations require --confirm to execute.");
        using var presenter = new SqlQueryPresenter(_session, Url);

        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'x'", CancellationToken.None);

        presenter.PendingDmlStatement.Should().Be("DELETE FROM account WHERE name = 'x'");
    }

    [Fact]
    public async Task ConfirmedWrite_CancelledByClosingTheTab_IsReportedAsPossiblyApplied()
    {
        using var screenCts = new CancellationTokenSource();
        _sql.OnExecute = r =>
        {
            screenCts.Cancel(); // the tab closes while the write runs
            return new OperationCanceledException(screenCts.Token);
        };
        using var presenter = new SqlQueryPresenter(_session, Url);

        await presenter.ExecuteAsync("UPDATE account SET name = 'y' WHERE name = 'x'", screenCts.Token, dmlConfirmed: true);

        _session.GetErrorService().RecentErrors.Should().ContainSingle(e =>
            e.Message.Contains("interrupted because its tab closed") && e.Message.Contains("may already have been applied"));
    }

    [Fact]
    public async Task ConfirmedWrite_TabClosedBeforeItWasSent_SaysNothingWasSent()
    {
        using var screenCts = new CancellationTokenSource();
        screenCts.Cancel();
        using var presenter = new SqlQueryPresenter(_session, Url);

        await presenter.ExecuteAsync("UPDATE account SET name = 'y' WHERE name = 'x'", screenCts.Token, dmlConfirmed: true);

        _sql.Requests.Should().BeEmpty();
        var error = _session.GetErrorService().RecentErrors.Should().ContainSingle().Subject;
        error.Message.Should().Contain("nothing was sent").And.NotContain("may already have been applied");
    }

    [Fact]
    public async Task UnconfirmedRun_AfterAConfirmedOne_IsNotConfirmed()
    {
        // The confirmation is an argument of the one run it was given for: an F5 started while a confirmed retry
        // runs, or after it, cannot inherit it.
        using var presenter = new SqlQueryPresenter(_session, Url);

        await presenter.ExecuteAsync("DELETE FROM account WHERE name = 'x'", CancellationToken.None, dmlConfirmed: true);
        await presenter.ExecuteAsync("DELETE FROM contact", CancellationToken.None);

        _sql.Requests.Select(r => r.DmlSafety!.IsConfirmed).Should().Equal(true, false);
    }

    [Fact]
    public async Task ConfirmAndRunDml_AfterTheTabSwitchedEnvironment_NamesAndWritesToThePresentersEnvironment()
    {
        // The presenter keeps the environment it was built with; a profile or environment switch changes only the
        // tab's. The dialog must name where the statement goes and ask for that environment's acknowledgement.
        await _envConfig.SaveConfigAsync(Url, type: EnvironmentType.Production);
        await _envConfig.SaveConfigAsync(OtherUrl, type: EnvironmentType.Development);
        var prompt = new RecordingPrompt(confirm: true, acknowledge: false);
        using var screen = new SqlQueryScreen(null, _session, Url, "Contoso Dev") { WriteConfirmationPrompt = prompt };
        screen.EnvironmentUrl = OtherUrl;
        screen.EnvironmentDisplayName = "Fabrikam Dev";
        screen.ProfileName = "other-profile";

        await screen.ConfirmAndRunDmlAsync("DELETE FROM account WHERE name = 'x'");

        var target = prompt.Requests.Single().Target;
        target.EnvironmentUrl.Should().Be(Url);
        target.DescribeEnvironment().Should().NotContain("Fabrikam").And.Contain(Url);
        target.ProfileName.Should().NotBe("other-profile");
        target.RequiresAcknowledgement.Should().BeTrue("the presenter's environment is Production");
        _sql.Requests.Should().BeEmpty("the Production acknowledgement was not ticked");

        prompt.Acknowledge = true;
        await screen.ConfirmAndRunDmlAsync("DELETE FROM account WHERE name = 'x'");

        _sql.Requests.Should().ContainSingle().Which.DmlSafety!.IsConfirmed.Should().BeTrue();
        _factory.CreationLog.Should().NotBeEmpty().And.OnlyContain(c => c.EnvironmentUrl == Url);
    }

    [Fact]
    public async Task F5_ThenDmlConfirmation_RunsTheStatementThatAsked_NotTheEditorsTextAtConfirmTime()
    {
        _sql.OnExecute = r => r.DmlSafety!.IsConfirmed
            ? null
            : new PpdsException(ErrorCodes.Query.DmlConfirmationRequired, "DML operations require --confirm to execute.");
        const string asked = "DELETE FROM account WHERE name = 'x'";
        using var screen = new SqlQueryScreen(null, _session, Url, "Contoso Dev");
        var prompt = new RecordingPrompt(confirm: true)
        {
            // The user edits the query while the confirmation is open.
            OnAsk = () => screen.QueryText = "DELETE FROM contact",
        };
        screen.WriteConfirmationPrompt = prompt;
        screen.QueryText = asked;

        screen.StartPresenterExecution();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_sql.Requests.Count < 2 && DateTime.UtcNow < deadline)
        {
            Terminal.Gui.Application.MainLoop.MainIteration();
            await Task.Delay(10);
        }

        prompt.Requests.Should().ContainSingle().Which.Details.Should().Contain("  " + asked);
        _sql.Requests.Select(r => (r.Sql, r.DmlSafety!.IsConfirmed)).Should().Equal((asked, false), (asked, true));
    }

    [Fact]
    public async Task Read_CancelledByClosingTheTab_IsNotReported()
    {
        using var screenCts = new CancellationTokenSource();
        _sql.OnExecute = r =>
        {
            screenCts.Cancel();
            return new OperationCanceledException(screenCts.Token);
        };
        using var presenter = new SqlQueryPresenter(_session, Url);

        await presenter.ExecuteAsync("SELECT name FROM account", screenCts.Token);

        _session.GetErrorService().RecentErrors.Should().BeEmpty();
    }

    [Fact]
    public void FormatDmlStatement_ShowsTheStatement_AndElidesALongScript()
    {
        var shown = SqlQueryScreen.FormatDmlStatement("\nDELETE FROM account\nWHERE name = 'x'\n\n");
        shown.Should().Equal("Statement:", "  DELETE FROM account", "  WHERE name = 'x'");

        var longScript = string.Join("\n", Enumerable.Range(1, 14).Select(i => $"UPDATE t{i} SET a = 1 WHERE id = {i}"));
        var elided = SqlQueryScreen.FormatDmlStatement(longScript);
        elided.Should().HaveCount(12).And.EndWith("  ... and 4 more line(s)");

        var wide = SqlQueryScreen.FormatDmlStatement(new string('x', 150));
        wide[1].Should().HaveLength(102).And.EndWith("...");
    }
}
