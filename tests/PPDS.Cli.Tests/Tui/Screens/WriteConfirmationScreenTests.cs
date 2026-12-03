using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Dialogs;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Screens;

/// <summary>
/// The TUI writes named in #1733 ask before they write, name the environment and profile, default to Cancel and
/// do no more than the user chose: plugin unregister, data import, publish and publish all. The prompt is replaced
/// by one that answers from <see cref="WriteConfirmationModel"/>, the rules the real dialog runs; the dialog itself
/// is driven in <c>WriteConfirmationDialogTests</c>.
/// </summary>
[Collection(nameof(PPDS.Cli.Tests.Tui.Dialogs.TerminalGuiApplicationCollection))]
[Trait("Category", "TuiUnit")]
public sealed class WriteConfirmationScreenTests : IDisposable
{
    private const string Url = "https://contoso-dev.crm.dynamics.com";

    private readonly TempProfileStore _profiles = new();
    private readonly string _tempDir;
    private readonly EnvironmentConfigStore _envConfig;
    private readonly Mock<IPluginRegistrationService> _registration = new();
    private readonly Mock<IServiceEndpointService> _endpoints = new();
    private readonly Mock<ICustomApiService> _customApis = new();
    private readonly Mock<IDataProviderService> _dataProviders = new();
    private readonly Mock<IWebResourceService> _webResources = new();
    private readonly Mock<ICmtDataReader> _dataReader = new();
    private readonly Mock<IImporter> _importer = new();
    private readonly Mock<IDependencyGraphBuilder> _graphBuilder = new();
    private readonly Mock<IExecutionPlanBuilder> _planBuilder = new();
    private readonly ExecutionPlan _plan = new();
    private readonly Mock<IMetadataAuthoringService> _metadata = new();
    private readonly InteractiveSession _session;

    public WriteConfirmationScreenTests()
    {
        // Some screens (the migration screen's progress bar) need a console driver to be built. Init installs a
        // main-loop synchronization context that no loop drives here, so the test's own context is put back.
        var context = SynchronizationContext.Current;
        Terminal.Gui.Application.Init(new Terminal.Gui.FakeDriver());
        SynchronizationContext.SetSynchronizationContext(context);

        _tempDir = Path.Combine(Path.GetTempPath(), "ppds-1733-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _envConfig = new EnvironmentConfigStore(Path.Combine(_tempDir, "environments.json"));
        _profiles.SeedProfilesAsync("dev-profile", TempProfileStore.CreateTestProfile("dev-profile", environmentUrl: Url))
            .GetAwaiter().GetResult();

        var factory = new MockServiceProviderFactory(services =>
        {
            services.AddSingleton(_registration.Object);
            services.AddSingleton(_endpoints.Object);
            services.AddSingleton(_customApis.Object);
            services.AddSingleton(_dataProviders.Object);
            services.AddSingleton(_webResources.Object);
            services.AddSingleton(_dataReader.Object);
            services.AddSingleton(_importer.Object);
            services.AddSingleton(_graphBuilder.Object);
            services.AddSingleton(_planBuilder.Object);
            services.AddSingleton(_metadata.Object);
            return services;
        });

        _session = new InteractiveSession(
            "dev-profile", _profiles.Store, _envConfig,
            new TuiStateStore(Path.Combine(_tempDir, "tui-state.json")), factory);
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

    /// <summary>Answers as the dialog would: presses the given button (and ticks what the test says first).</summary>
    private sealed class ModelPrompt : IWriteConfirmationPrompt
    {
        private readonly Action<WriteConfirmationModel> _act;
        public ModelPrompt(Action<WriteConfirmationModel> act) => _act = act;
        public List<WriteConfirmationRequest> Requests { get; } = new();

        public Task<WriteConfirmationResult> AskAsync(WriteConfirmationRequest request)
        {
            Requests.Add(request);
            var model = new WriteConfirmationModel(request);
            _act(model);
            return Task.FromResult(model.Result);
        }

        /// <summary>Enter on a fresh dialog: presses the default button.</summary>
        public static ModelPrompt PressDefault() => new(m => m.Press(m.DefaultButtonIndex));

        public static ModelPrompt Confirm(bool cascade = false) => new(m =>
        {
            m.OptionSelected = cascade;
            m.Acknowledged = true;
            m.Press(WriteConfirmationModel.ConfirmButtonIndex);
        });

        /// <summary>Presses the confirm button without ticking the acknowledgement.</summary>
        public static ModelPrompt ConfirmWithoutAcknowledgement() => new(m => m.Press(WriteConfirmationModel.ConfirmButtonIndex));
    }

    private async Task SetTypeAsync(EnvironmentType type)
        => await _envConfig.SaveConfigAsync(Url, type: type);

    private PluginRegistrationScreen PluginScreen(IWriteConfirmationPrompt prompt)
        => new(_session, Url) { WriteConfirmationPrompt = prompt };

    private static PluginTreeNode Node(string type, string name = "Contoso.Plugins")
        => new() { NodeType = type, Id = Guid.NewGuid(), DisplayName = name };

    // ── Plugin unregister ──

    [Fact]
    public async Task Unregister_DefaultButton_RemovesNothing()
    {
        await SetTypeAsync(EnvironmentType.Development);
        var prompt = ModelPrompt.PressDefault();
        using var screen = PluginScreen(prompt);

        await screen.UnregisterAsync(Node("assembly"));

        prompt.Requests.Should().ContainSingle();
        _registration.Verify(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unregister_Assembly_CascadesOnlyWhenTicked(bool cascade)
    {
        await SetTypeAsync(EnvironmentType.Development);
        _registration.Setup(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult { EntityName = "Contoso.Plugins", EntityType = "Assembly" });
        var node = Node("assembly");
        using var screen = PluginScreen(ModelPrompt.Confirm(cascade));

        await screen.UnregisterAsync(node);

        _registration.Verify(s => s.UnregisterAssemblyAsync(node.Id, cascade, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unregister_EveryType_WithoutTheCascade_PassesNoForce()
    {
        await SetTypeAsync(EnvironmentType.Development);
        _registration.Setup(s => s.UnregisterPackageAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult());
        _registration.Setup(s => s.UnregisterPluginTypeAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult());
        _registration.Setup(s => s.UnregisterStepAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult());
        using var screen = PluginScreen(ModelPrompt.Confirm(cascade: false));

        await screen.UnregisterAsync(Node("package"));
        await screen.UnregisterAsync(Node("type"));
        await screen.UnregisterAsync(Node("step"));
        await screen.UnregisterAsync(Node("webhook"));
        await screen.UnregisterAsync(Node("serviceEndpoint"));
        await screen.UnregisterAsync(Node("customApi"));
        await screen.UnregisterAsync(Node("dataSource"));

        _registration.Verify(s => s.UnregisterPackageAsync(It.IsAny<Guid>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _registration.Verify(s => s.UnregisterPluginTypeAsync(It.IsAny<Guid>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _registration.Verify(s => s.UnregisterStepAsync(It.IsAny<Guid>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _endpoints.Verify(s => s.UnregisterAsync(It.IsAny<Guid>(), false, It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _customApis.Verify(s => s.UnregisterAsync(It.IsAny<Guid>(), false, It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _dataProviders.Verify(s => s.UnregisterDataSourceAsync(It.IsAny<Guid>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _registration.Verify(s => s.UnregisterPackageAsync(It.IsAny<Guid>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_Dialog_NamesEnvironmentProfileAndOffersTheCascadeOffByDefault()
    {
        await SetTypeAsync(EnvironmentType.Development);
        var prompt = ModelPrompt.PressDefault();
        using var screen = PluginScreen(prompt);

        await screen.UnregisterAsync(Node("step", "Contoso: Create of account"));
        await screen.UnregisterAsync(Node("image", "PreImage"));

        var step = prompt.Requests[0];
        step.Summary.Should().Be("Unregister step 'Contoso: Create of account'.");
        step.ConfirmLabel.Should().Be("Unregister");
        step.OptionLabel.Should().Contain("cascade");
        step.Target.EnvironmentUrl.Should().Be(Url);
        step.Target.EnvironmentName.Should().Be("Contoso Dev");
        step.Target.ProfileName.Should().Be("dev-profile");
        new WriteConfirmationModel(step).OptionSelected.Should().BeFalse();

        prompt.Requests[1].OptionLabel.Should().BeNull("an image has no children to cascade to");
    }

    [Fact]
    public async Task Unregister_ProductionEnvironment_ConfirmWithoutAcknowledgement_RemovesNothing()
    {
        await SetTypeAsync(EnvironmentType.Production);
        var prompt = ModelPrompt.ConfirmWithoutAcknowledgement();
        using var screen = PluginScreen(prompt);

        await screen.UnregisterAsync(Node("assembly"));

        prompt.Requests.Single().Target.RequiresAcknowledgement.Should().BeTrue();
        _registration.Verify(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_UntypedEnvironment_NeedsTheAcknowledgement()
    {
        // No saved entry: treated as Production, as every other writer does.
        var prompt = ModelPrompt.PressDefault();
        using var screen = PluginScreen(prompt);

        await screen.UnregisterAsync(Node("assembly"));

        var target = prompt.Requests.Single().Target;
        target.Protection.Should().Be(ProtectionLevel.Production);
        target.RequiresAcknowledgement.Should().BeTrue();
    }

    [Fact]
    public async Task Unregister_ChildrenWithoutCascade_ReportsNothingRemovedInTuiWords()
    {
        await SetTypeAsync(EnvironmentType.Development);
        _registration.Setup(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnregisterException("Cannot unregister assembly. Use --force to cascade delete all children.",
                "Contoso.Plugins", "Assembly", ErrorCodes.Plugin.HasChildren, typeCount: 1, stepCount: 2));
        using var screen = PluginScreen(ModelPrompt.Confirm(cascade: false));

        await screen.UnregisterAsync(Node("assembly"));

        var error = _session.GetErrorService().RecentErrors
            .Single(e => e.Message.Contains("still has child registrations"));
        error.Message.Should().Contain("nothing was removed").And.NotContain("--force");
    }

    [Fact]
    public void UnregisterPlan_OffersTheCascadeForEveryTypeThatHasChildren()
    {
        foreach (var type in new[] { "package", "assembly", "type", "step", "webhook", "serviceEndpoint", "customApi", "dataSource" })
            PluginRegistrationScreen.GetUnregisterPlan(type)!.CascadeOption.Should().NotBeNullOrEmpty(type);
        foreach (var type in new[] { "image", "dataProvider" })
            PluginRegistrationScreen.GetUnregisterPlan(type)!.CascadeOption.Should().BeNull(type);
        PluginRegistrationScreen.GetUnregisterPlan("loading").Should().BeNull();
    }

    [Fact]
    public async Task WriteTarget_UnreadableConfiguration_IsTreatedAsProduction()
    {
        var config = new Mock<PPDS.Cli.Services.Environment.IEnvironmentConfigService>();
        config.Setup(c => c.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("locked"));

        var target = await WriteTarget.ResolveAsync(config.Object, Url, "Contoso Dev", "dev-profile", CancellationToken.None);

        target.Protection.Should().Be(ProtectionLevel.Production);
        target.RequiresAcknowledgement.Should().BeTrue();
        target.DescribeProtection().Should().Contain("could not be read");
    }

    [Fact]
    public async Task WriteTarget_Development_NeedsNoAcknowledgement()
    {
        await SetTypeAsync(EnvironmentType.Development);

        var target = await WriteTarget.ResolveAsync(_session.EnvironmentConfigService, Url, null, null, CancellationToken.None);

        target.RequiresAcknowledgement.Should().BeFalse();
        target.DescribeProfile().Should().Be("(active profile)");
    }

    // ── Data import ──

    private static MigrationData Data() => new()
    {
        EntityData = new Dictionary<string, IReadOnlyList<Entity>>
        {
            ["account"] = [new Entity("account"), new Entity("account"), new Entity("account")],
            ["contact"] = [new Entity("contact"), new Entity("contact")],
        }
    };

    private void VerifyNoImport()
    {
        _importer.Verify(i => i.ImportAsync(It.IsAny<string>(), It.IsAny<ImportOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);
        _importer.Verify(i => i.ImportAsync(It.IsAny<MigrationData>(), It.IsAny<ExecutionPlan>(), It.IsAny<ImportOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void SetUpPlan()
        => _planBuilder.Setup(b => b.Build(It.IsAny<DependencyGraph>(), It.IsAny<MigrationSchema>())).Returns(_plan);

    [Fact]
    public async Task Import_DefaultButton_DoesNotImport()
    {
        await SetTypeAsync(EnvironmentType.Development);
        _dataReader.Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Data());
        var prompt = ModelPrompt.PressDefault();
        using var screen = new MigrationScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.StartImportAsync("data.zip");

        prompt.Requests.Should().ContainSingle();
        VerifyNoImport();
    }

    [Fact]
    public async Task Import_Confirm_ImportsTheRecordsAndOptionsTheDialogShowed_WithoutReadingTheFileAgain()
    {
        await SetTypeAsync(EnvironmentType.Development);
        var shown = Data();
        _dataReader.Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(shown);
        SetUpPlan();
        ImportOptions? imported = null;
        _importer.Setup(i => i.ImportAsync(It.IsAny<MigrationData>(), It.IsAny<ExecutionPlan>(), It.IsAny<ImportOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Callback<MigrationData, ExecutionPlan, ImportOptions?, IProgressReporter?, CancellationToken>((_, _, o, _, _) => imported = o)
            .ReturnsAsync(new ImportResult());
        using var screen = new MigrationScreen(_session, Url) { WriteConfirmationPrompt = ModelPrompt.Confirm() };

        await screen.StartImportAsync("data.zip");

        // One read, for the dialog; the import writes that data, so a change to the file afterwards cannot reach it.
        _dataReader.Verify(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _importer.Verify(i => i.ImportAsync(shown, _plan, It.IsAny<ImportOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _importer.Verify(i => i.ImportAsync(It.IsAny<string>(), It.IsAny<ImportOptions>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Never);
        imported!.Mode.Should().Be(ImportMode.Upsert);
    }

    [Fact]
    public void ImportDetails_ShowEveryOptionThatChangesWhatIsWritten()
    {
        var details = MigrationScreen.BuildImportDetails(Data(), new ImportOptions
        {
            Mode = ImportMode.Create,
            ImpersonateOwners = true,
            ContinueOnError = false,
            SkipMissingColumns = true,
            ResolveExternalLookups = true,
            SkipUnresolvedLookups = false,
        });

        details[0].Should().Be("Mode: Create. Impersonate owners: yes. Continue on error: no.");
        details[1].Should().Be("Skip missing columns: yes. Resolve external lookups: yes. Skip unresolved lookups: no.");
    }

    [Fact]
    public async Task Import_TabClosedAfterConfirmingButBeforeSending_SaysNothingWasSent()
    {
        await SetTypeAsync(EnvironmentType.Development);
        _dataReader.Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Data());
        SetUpPlan();
        MigrationScreen? screen = null;
        var prompt = new ModelPrompt(m =>
        {
            m.Acknowledged = true;
            m.Press(WriteConfirmationModel.ConfirmButtonIndex);
            screen!.Dispose(); // the tab closes as the dialog closes
        });
        screen = new MigrationScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.StartImportAsync("data.zip");

        VerifyNoImport();
        var error = _session.GetErrorService().RecentErrors.Should().ContainSingle().Subject;
        error.Message.Should().Contain("nothing was sent").And.NotContain("may already have been applied");
    }

    [Fact]
    public async Task Import_Dialog_NamesEnvironmentProfileAndRecordCounts()
    {
        await SetTypeAsync(EnvironmentType.Production);
        _dataReader.Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Data());
        var prompt = ModelPrompt.ConfirmWithoutAcknowledgement();
        using var screen = new MigrationScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.StartImportAsync(Path.Combine("exports", "data.zip"));

        var request = prompt.Requests.Single();
        request.Summary.Should().Be("Import 5 record(s) of 2 table(s) from data.zip.");
        request.Details.Should().Contain("  account: 3").And.Contain("  contact: 2");
        request.Details![0].Should().StartWith("Mode: Upsert.");
        request.Target.DescribeEnvironment().Should().Be($"Contoso Dev ({Url})");
        request.Target.ProfileName.Should().Be("dev-profile");
        request.Target.RequiresAcknowledgement.Should().BeTrue();
        VerifyNoImport();
    }

    [Fact]
    public async Task Import_UnreadableDataFile_AsksNothingAndImportsNothing()
    {
        _dataReader.Setup(r => r.ReadAsync(It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileNotFoundException("missing"));
        var prompt = ModelPrompt.Confirm();
        using var screen = new MigrationScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.StartImportAsync("missing.zip");

        prompt.Requests.Should().BeEmpty();
        VerifyNoImport();
    }

    // ── Publish all ──

    [Fact]
    public async Task PublishAll_DefaultButton_PublishesNothing()
    {
        await SetTypeAsync(EnvironmentType.Development);
        var prompt = ModelPrompt.PressDefault();
        using var screen = new WebResourcesScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.PublishAllAsync();

        var request = prompt.Requests.Single();
        request.Title.Should().Be("Publish All Customizations");
        request.Target.EnvironmentUrl.Should().Be(Url);
        _webResources.Verify(s => s.PublishAllAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishAll_TabClosedAfterConfirmingButBeforeSending_SaysNothingWasSent()
    {
        await SetTypeAsync(EnvironmentType.Development);
        WebResourcesScreen? screen = null;
        var prompt = new ModelPrompt(m =>
        {
            m.Press(WriteConfirmationModel.ConfirmButtonIndex);
            screen!.Dispose();
        });
        screen = new WebResourcesScreen(_session, Url) { WriteConfirmationPrompt = prompt };

        await screen.PublishAllAsync();

        _webResources.Verify(s => s.PublishAllAsync(It.IsAny<CancellationToken>()), Times.Never);
        _session.GetErrorService().RecentErrors.Should().ContainSingle()
            .Which.Message.Should().Contain("nothing was sent").And.NotContain("Failed");
    }

    [Fact]
    public async Task Unregister_TabClosedAfterConfirmingButBeforeSending_SaysNothingWasSent_NotFailedToUnregister()
    {
        await SetTypeAsync(EnvironmentType.Development);
        PluginRegistrationScreen? screen = null;
        var prompt = new ModelPrompt(m =>
        {
            m.Press(WriteConfirmationModel.ConfirmButtonIndex);
            screen!.Dispose();
        });
        screen = PluginScreen(prompt);

        await screen.UnregisterAsync(Node("assembly"));

        _registration.Verify(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        var error = _session.GetErrorService().RecentErrors.Should().ContainSingle().Subject;
        error.Message.Should().Contain("nothing was sent").And.NotContain("Failed to unregister");
    }

    [Fact]
    public async Task Unregister_TabClosedWhileTheUnregisterRuns_IsReportedAsPossiblyApplied()
    {
        await SetTypeAsync(EnvironmentType.Development);
        PluginRegistrationScreen? screen = null;
        _registration.Setup(s => s.UnregisterAssemblyAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, bool, CancellationToken>((_, _, ct) =>
            {
                screen!.Dispose(); // the tab closes while the unregister runs
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new UnregisterResult());
            });
        screen = PluginScreen(ModelPrompt.Confirm());

        await screen.UnregisterAsync(Node("assembly"));

        _session.GetErrorService().RecentErrors.Should().ContainSingle()
            .Which.Message.Should().Contain("may already have been applied");
    }

    // ── Metadata delete ──

    private MetadataExplorerScreen MetadataScreen(IWriteConfirmationPrompt prompt)
        => new(_session, Url) { WriteConfirmationPrompt = prompt };

    [Fact]
    public async Task MetadataDelete_DefaultButton_DeletesNothing_ForEveryKind()
    {
        await SetTypeAsync(EnvironmentType.Development);
        var prompt = ModelPrompt.PressDefault();
        using var screen = MetadataScreen(prompt);

        await screen.DeleteColumnAsync("account", "new_score");
        await screen.DeleteRelationshipAsync("new_account_contact");
        await screen.DeleteKeyAsync("account", "new_accountkey");
        await screen.DeleteGlobalChoiceAsync("new_region");

        prompt.Requests.Should().HaveCount(4);
        _metadata.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MetadataDelete_Dialog_NamesEnvironmentProfileAndProtection_AndNeedsTheAcknowledgementOnProduction()
    {
        await SetTypeAsync(EnvironmentType.Production);
        var prompt = ModelPrompt.ConfirmWithoutAcknowledgement();
        using var screen = MetadataScreen(prompt);

        await screen.DeleteColumnAsync("account", "new_score");

        var request = prompt.Requests.Single();
        request.Title.Should().Be("Delete Column");
        request.Summary.Should().Be("Delete column 'new_score'.");
        request.ConfirmLabel.Should().Be("Delete");
        request.Target.DescribeEnvironment().Should().Be($"Contoso Dev ({Url})");
        request.Target.ProfileName.Should().Be("dev-profile");
        request.Target.RequiresAcknowledgement.Should().BeTrue();
        new WriteConfirmationModel(request).Message.Should().Contain("Protection:");
        _metadata.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MetadataDelete_Confirmed_DeletesExactlyTheNamedItem()
    {
        await SetTypeAsync(EnvironmentType.Development);
        using var screen = MetadataScreen(ModelPrompt.Confirm());

        await screen.DeleteColumnAsync("account", "new_score");
        await screen.DeleteRelationshipAsync("new_account_contact");
        await screen.DeleteKeyAsync("account", "new_accountkey");
        await screen.DeleteGlobalChoiceAsync("new_region");

        _metadata.Verify(s => s.DeleteColumnAsync(
            It.Is<DeleteColumnRequest>(r => r.EntityLogicalName == "account" && r.ColumnLogicalName == "new_score"),
            It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _metadata.Verify(s => s.DeleteRelationshipAsync(
            It.Is<DeleteRelationshipRequest>(r => r.SchemaName == "new_account_contact"),
            It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _metadata.Verify(s => s.DeleteKeyAsync(
            It.Is<DeleteKeyRequest>(r => r.EntityLogicalName == "account" && r.KeyLogicalName == "new_accountkey"),
            It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        _metadata.Verify(s => s.DeleteGlobalChoiceAsync(
            It.Is<DeleteGlobalChoiceRequest>(r => r.Name == "new_region"),
            It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
