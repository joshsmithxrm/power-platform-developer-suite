using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Tui.Dialogs;
using PPDS.Cli.Tui.Dialogs.Metadata;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Models;
using Terminal.Gui;

namespace PPDS.Cli.Tui.Screens;

/// <summary>
/// TUI screen for browsing Dataverse entity metadata including attributes,
/// relationships, keys, privileges, and choices.
/// </summary>
internal sealed class MetadataExplorerScreen : TuiScreenBase
{
    private readonly FrameView _entitiesFrame;
    private readonly TextField _searchField;
    private readonly ListView _entityList;
    private readonly FrameView _detailsFrame;
    private readonly TableView _detailTable;
    private readonly Label _statusLabel;
    private readonly Button[] _tabButtons;
    private readonly Action[] _tabClickHandlers;

    // Action bar buttons
    private readonly Button _newButton;
    private readonly Button _editButton;
    private readonly Button _deleteButton;
    private readonly Action _newClickHandler;
    private readonly Action _editClickHandler;
    private readonly Action _deleteClickHandler;

    private List<EntitySummary> _allEntities = [];
    private List<EntitySummary> _filteredEntities = [];
    private EntityMetadataDto? _selectedEntity;
    private IReadOnlyList<OptionSetMetadataDto>? _globalOptionSets;
    private int _activeTabIndex;
    private object? _filterDebounceToken;
    private CancellationTokenSource? _loadCts;
    private int _lastSelectedIndex = -1;

    private const int FilterDebounceMs = 300;

    private static readonly string[] TabNames = ["Attributes", "Relationships", "Keys", "Privileges", "Choices"];

    /// <summary>Tab indices for action bar context sensitivity.</summary>
    private const int TabAttributes = 0;
    private const int TabRelationships = 1;
    private const int TabKeys = 2;
    private const int TabPrivileges = 3;
    private const int TabChoices = 4;

    public override string Title => "Metadata";

    public MetadataExplorerScreen(InteractiveSession session, string? environmentUrl = null)
        : base(session, environmentUrl)
    {
        // Left pane: entity list with search
        _entitiesFrame = new FrameView("Entities")
        {
            X = 0,
            Y = 0,
            Width = Dim.Percent(35),
            Height = Dim.Fill(1) // leave room for status label
        };

        _searchField = new TextField("")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            ColorScheme = TuiColorPalette.TextInput
        };

        _entityList = new ListView
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = TuiColorPalette.Default
        };

        _entitiesFrame.Add(_searchField, _entityList);

        // Right pane: details with tab buttons, action bar, and table
        _detailsFrame = new FrameView("Details")
        {
            X = Pos.Right(_entitiesFrame),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(1)
        };

        // Create tab buttons
        _tabButtons = new Button[TabNames.Length];
        _tabClickHandlers = new Action[TabNames.Length];
        Button? previousButton = null;
        for (int i = 0; i < TabNames.Length; i++)
        {
            var idx = i;
            _tabButtons[i] = new Button(TabNames[i])
            {
                X = previousButton is null ? 0 : Pos.Right(previousButton) + 1,
                Y = 0,
                ColorScheme = i == 0 ? TuiColorPalette.TabActive : TuiColorPalette.TabInactive
            };
            _tabClickHandlers[i] = () => SwitchTab(idx);
            _tabButtons[i].Clicked += _tabClickHandlers[i];
            previousButton = _tabButtons[i];
        }

        // Action bar: New, Edit, Delete buttons (row below tabs)
        _newButton = new Button("[New]") { X = 0, Y = 1 };
        _editButton = new Button("[Edit]") { X = Pos.Right(_newButton) + 1, Y = 1 };
        _deleteButton = new Button("[Delete]") { X = Pos.Right(_editButton) + 1, Y = 1 };

        _newClickHandler = OnNewClicked;
        _editClickHandler = OnEditClicked;
        _deleteClickHandler = OnDeleteClicked;

        _newButton.Clicked += _newClickHandler;
        _editButton.Clicked += _editClickHandler;
        _deleteButton.Clicked += _deleteClickHandler;

        _detailTable = new TableView
        {
            X = 0,
            Y = 3, // shifted down for action bar
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            FullRowSelect = true,
            Style = { ShowHorizontalHeaderOverline = false, ShowHorizontalHeaderUnderline = true }
        };

        foreach (var btn in _tabButtons) _detailsFrame.Add(btn);
        _detailsFrame.Add(_newButton, _editButton, _deleteButton);
        _detailsFrame.Add(_detailTable);

        // Status label at bottom
        _statusLabel = new Label
        {
            X = 0,
            Y = Pos.Bottom(_entitiesFrame),
            Width = Dim.Fill(),
            Height = 1,
            Text = "Loading...",
            ColorScheme = TuiColorPalette.Default
        };

        Content.Add(_entitiesFrame, _detailsFrame, _statusLabel);

        // Wire up events
        _searchField.TextChanged += OnSearchTextChanged;
        _entityList.SelectedItemChanged += OnEntitySelectionChanged;

        // Update action bar for initial tab state
        UpdateActionBarVisibility();

        // Kick off initial load
        if (EnvironmentUrl != null)
        {
            ErrorService.FireAndForget(LoadEntitiesAsync(), "Metadata.InitialLoad");
        }
        else
        {
            _statusLabel.Text = "No environment selected. Use the status bar to connect.";
        }
    }

    protected override void RegisterHotkeys(IHotkeyRegistry registry)
    {
        RegisterHotkey(registry, Key.CtrlMask | Key.R, "Refresh", () => ErrorService.FireAndForget(LoadEntitiesAsync(), "Metadata.Refresh"));
        RegisterHotkey(registry, Key.CtrlMask | Key.F, "Focus search", () => _searchField.SetFocus());
        RegisterHotkey(registry, Key.CtrlMask | Key.O, "Open in Maker", OpenInMaker);
        RegisterHotkey(registry, Key.CtrlMask | Key.N, "New", OnNewClicked);
        RegisterHotkey(registry, Key.CtrlMask | Key.E, "Edit", OnEditClicked);
        RegisterHotkey(registry, Key.CtrlMask | Key.D, "Delete", OnDeleteClicked);
        RegisterHotkey(registry, Key.CtrlMask | Key.Tab, "Next tab", NextTab);
        RegisterHotkey(registry, Key.CtrlMask | Key.ShiftMask | Key.Tab, "Previous tab", PreviousTab);
    }

    /// <summary>
    /// Gets the currently active tab index (0-based). Exposed for testing.
    /// </summary>
    internal int GetActiveTabIndex() => _activeTabIndex;

    /// <summary>
    /// Calls OnNewClicked(). Exposed for testing.
    /// </summary>
    internal void OnNewClickedForTest() => OnNewClicked();

    /// <summary>
    /// Moves to the next detail panel tab (wraps around).
    /// Ctrl+Tab navigates forward through Attributes, Relationships, Keys, Privileges, Choices.
    /// </summary>
    internal void NextTab()
    {
        var next = (_activeTabIndex + 1) % TabNames.Length;
        SwitchTab(next);
    }

    /// <summary>
    /// Moves to the previous detail panel tab (wraps around).
    /// Ctrl+Shift+Tab navigates backward through the tabs.
    /// </summary>
    internal void PreviousTab()
    {
        var prev = (_activeTabIndex - 1 + TabNames.Length) % TabNames.Length;
        SwitchTab(prev);
    }

    #region Action Bar

    /// <summary>
    /// Updates action bar button visibility based on the active tab.
    /// Privileges tab is read-only, so all action buttons are hidden.
    /// </summary>
    internal void UpdateActionBarVisibility()
    {
        if (Application.Driver == null) return;
        bool showActions = _activeTabIndex != TabPrivileges;
        _newButton.Visible = showActions;
        _editButton.Visible = showActions;
        _deleteButton.Visible = showActions;
    }

    private void OnNewClicked()
    {
        if (EnvironmentUrl == null) return;

        // When no entity is selected, any tab routes to CreateTable (L11-a fix).
        // This lets the user create a new table regardless of which tab is active.
        if (_selectedEntity == null)
        {
            OpenCreateTableDialog();
            return;
        }

        switch (_activeTabIndex)
        {
            case TabAttributes:
                OpenCreateColumnDialog();
                break;
            case TabRelationships:
                OpenCreateRelationshipDialog();
                break;
            case TabKeys:
                OpenCreateKeyDialog();
                break;
            case TabChoices:
                OpenCreateChoiceDialog();
                break;
            default:
                // Entity-level new (tab==Attributes with entity selected falls through here too)
                OpenCreateTableDialog();
                break;
        }
    }

    private void OnEditClicked()
    {
        if (EnvironmentUrl == null || _selectedEntity == null) return;

        switch (_activeTabIndex)
        {
            case TabAttributes:
                EditSelectedAttribute();
                break;
            case TabRelationships:
                _statusLabel.Text = "Relationship editing requires cascade configuration. Use CLI: ppds metadata relationship update";
                break;
            case TabKeys:
                _statusLabel.Text = "Keys cannot be updated — use delete and recreate";
                break;
            case TabChoices:
                EditSelectedItemDisplayName();
                break;
        }
    }

    private void OnDeleteClicked()
    {
        if (EnvironmentUrl == null || _selectedEntity == null) return;

        switch (_activeTabIndex)
        {
            case TabAttributes:
                DeleteSelectedAttribute();
                break;
            case TabRelationships:
                DeleteSelectedRelationship();
                break;
            case TabKeys:
                DeleteSelectedKey();
                break;
            case TabChoices:
                DeleteSelectedChoice();
                break;
        }
    }

    #endregion

    #region Create Dialogs

    private void OpenCreateTableDialog()
    {
        using var dialog = new CreateTableDialog(Session);
        Application.Run(dialog);
        if (dialog.Result is { } request)
        {
            _statusLabel.Text = "Creating table...";
            ErrorService.FireAndForget(ExecuteCreateTableAsync(request), "Metadata.CreateTable");
        }
    }

    private async Task ExecuteCreateTableAsync(CreateTableRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var result = await service.CreateTableAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Table created: {result.LogicalName}";
            });

            await LoadEntitiesAsync();
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("table", ex), ex, "Metadata.CreateTable", "entities",
                LoadEntitiesAsync);
        }
    }

    private void OpenCreateColumnDialog()
    {
        using var dialog = new CreateColumnDialog(_selectedEntity!.LogicalName, Session);
        Application.Run(dialog);
        if (dialog.Result is { } request)
        {
            _statusLabel.Text = "Creating column...";
            ErrorService.FireAndForget(ExecuteCreateColumnAsync(request), "Metadata.CreateColumn");
        }
    }

    private async Task ExecuteCreateColumnAsync(CreateColumnRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var result = await service.CreateColumnAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Column created: {result.LogicalName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("column", ex), ex, "Metadata.CreateColumn", _selectedEntity?.LogicalName,
                () => LoadEntityDetailAsync(_selectedEntity!.LogicalName));
        }
    }

    private void OpenCreateRelationshipDialog()
    {
        using var dialog = new CreateRelationshipDialog(_selectedEntity!.LogicalName, Session);
        Application.Run(dialog);

        if (dialog.OneToManyResult is { } oneToMany)
        {
            _statusLabel.Text = "Creating relationship...";
            ErrorService.FireAndForget(ExecuteCreateOneToManyAsync(oneToMany), "Metadata.CreateRelationship");
        }
        else if (dialog.ManyToManyResult is { } manyToMany)
        {
            _statusLabel.Text = "Creating relationship...";
            ErrorService.FireAndForget(ExecuteCreateManyToManyAsync(manyToMany), "Metadata.CreateRelationship");
        }
    }

    private async Task ExecuteCreateOneToManyAsync(CreateOneToManyRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.CreateOneToManyAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Relationship created: {request.SchemaName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("relationship", ex), ex, "Metadata.CreateRelationship", _selectedEntity?.LogicalName,
                () => LoadEntityDetailAsync(_selectedEntity!.LogicalName));
        }
    }

    private async Task ExecuteCreateManyToManyAsync(CreateManyToManyRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.CreateManyToManyAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Relationship created: {request.SchemaName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("relationship", ex), ex, "Metadata.CreateRelationship", _selectedEntity?.LogicalName,
                () => LoadEntityDetailAsync(_selectedEntity!.LogicalName));
        }
    }

    private void OpenCreateChoiceDialog()
    {
        using var dialog = new CreateChoiceDialog(Session);
        Application.Run(dialog);
        if (dialog.Result is { } request)
        {
            _statusLabel.Text = "Creating global choice...";
            ErrorService.FireAndForget(ExecuteCreateChoiceAsync(request), "Metadata.CreateChoice");
        }
    }

    private async Task ExecuteCreateChoiceAsync(CreateGlobalChoiceRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var result = await service.CreateGlobalChoiceAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Global choice created: {result.Name}";
            });

            if (_selectedEntity != null)
            {
                await LoadEntityDetailAsync(_selectedEntity.LogicalName);
            }
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("global choice", ex), ex, "Metadata.CreateChoice", _selectedEntity?.LogicalName,
                () => _selectedEntity != null ? LoadEntityDetailAsync(_selectedEntity.LogicalName) : Task.FromResult(true));
        }
    }

    private void OpenCreateKeyDialog()
    {
        using var dialog = new CreateKeyDialog(_selectedEntity!.LogicalName, Session);
        Application.Run(dialog);
        if (dialog.Result is { } request)
        {
            _statusLabel.Text = "Creating alternate key...";
            ErrorService.FireAndForget(ExecuteCreateKeyAsync(request), "Metadata.CreateKey");
        }
    }

    private async Task ExecuteCreateKeyAsync(CreateKeyRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var result = await service.CreateKeyAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Key created: {result.SchemaName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            await ReportWriteFailureAsync(CreateErrorTitle("key", ex), ex, "Metadata.CreateKey", _selectedEntity?.LogicalName,
                () => LoadEntityDetailAsync(_selectedEntity!.LogicalName));
        }
    }

    /// <summary>
    /// A create or update that raised WRITE_NOT_CONFIRMED did write the object; only its labels could not be confirmed.
    /// </summary>
    internal static bool CreatedButNotConfirmed(Exception ex)
        => ex is PPDS.Cli.Infrastructure.Errors.PpdsException { ErrorCode: MetadataErrorCodes.WriteNotConfirmed };

    /// <summary>The error title for a failed create: never "Failed to create" when the object was created.</summary>
    internal static string CreateErrorTitle(string what, Exception ex)
        => CreatedButNotConfirmed(ex) ? $"Created {what}, but its labels are not confirmed" : $"Failed to create {what}";

    /// <summary>The error title for a failed update: never "Failed to update" when the update was written.</summary>
    internal static string UpdateErrorTitle(string what, Exception ex)
        => CreatedButNotConfirmed(ex) ? $"Updated {what}, but its labels are not confirmed" : $"Failed to update {what}";

    /// <summary>
    /// Reports a failed create or update under <paramref name="title"/> and shows its message in the status line.
    /// When the write happened and only its labels are unconfirmed (WRITE_NOT_CONFIRMED), the view is reloaded so it
    /// shows what is stored, and the message is set again after the reload, which writes its own status, so the
    /// "not confirmed" text is the line's final state; a failed reload is appended to it. The loaders report their
    /// own failures, so an exception that escapes <paramref name="reload"/> is a programming error: it is not caught
    /// here and reaches the caller's fire-and-forget error reporting.
    /// </summary>
    internal async Task ReportWriteFailureAsync(
        string title, Exception ex, string context, string? reloadTarget, Func<Task<bool>> reload)
    {
        var status = $"Error: {ex.Message}";
        OnUiThread(() =>
        {
            ErrorService.ReportError(title, ex, context);
            _statusLabel.Text = status;
        });

        if (!CreatedButNotConfirmed(ex)) return;

        var reloaded = await reload();
        OnUiThread(() => _statusLabel.Text = WithReloadOutcome(status, reloadTarget, reloaded));
    }

    /// <summary>Runs on the UI loop when there is one; inline otherwise (unit tests run without one).</summary>
    private static void OnUiThread(Action action)
    {
        if (Application.MainLoop is { } loop) loop.Invoke(action);
        else action();
    }

    /// <summary>The status line's text. Exposed for testing.</summary>
    internal string StatusTextForTest
    {
        get => _statusLabel.Text?.ToString() ?? "";
        set => _statusLabel.Text = value;
    }

    #endregion

    #region Edit Operations

    private string? PromptForSolution()
    {
        using var solutionField = new TextField("") { X = 1, Y = 1, Width = Dim.Fill(1) };
        using var dlg = new Dialog("Solution Required", 50, 7);
        dlg.Add(new Label("Solution unique name:") { X = 1, Y = 0 }, solutionField);
        using var okBtn = new Button("OK", true);
        string? result = null;
        okBtn.Clicked += () => { result = solutionField.Text?.ToString()?.Trim(); Application.RequestStop(); };
        using var cancelBtn = new Button("Cancel");
        cancelBtn.Clicked += () => Application.RequestStop();
        dlg.AddButton(okBtn);
        dlg.AddButton(cancelBtn);
        Application.Run(dlg);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private void EditSelectedAttribute()
    {
        if (_selectedEntity == null || _detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var displayName = _detailTable.Table.Rows[row]["DisplayName"]?.ToString() ?? "";
        var logicalName = _detailTable.Table.Rows[row]["LogicalName"]?.ToString() ?? "";

        using var dialog = new EditPropertyDialog("Display Name", displayName, Session);
        Application.Run(dialog);

        if (dialog.UpdatedValue is { } newValue && newValue != displayName)
        {
            var solutionName = PromptForSolution();
            if (string.IsNullOrWhiteSpace(solutionName)) return;

            var request = new UpdateColumnRequest
            {
                SolutionUniqueName = solutionName,
                EntityLogicalName = _selectedEntity.LogicalName,
                ColumnLogicalName = logicalName,
                DisplayName = newValue
            };
            _statusLabel.Text = "Updating column...";
            ErrorService.FireAndForget(ExecuteUpdateColumnAsync(request), "Metadata.EditColumn");
        }
    }

    private async Task ExecuteUpdateColumnAsync(UpdateColumnRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var labelResult = await service.UpdateColumnAsync(request, reporter, ScreenCancellation);

            var entity = _selectedEntity!.LogicalName;
            var reloaded = await LoadEntityDetailAsync(entity);

            // Set after the reload, which writes its own status, so a label notice stays visible; a failed reload
            // keeps its error in the line.
            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = WithReloadOutcome(UpdatedStatus("Column", request.ColumnLogicalName, labelResult), entity, reloaded);
            });
        }
        catch (Exception ex)
        {
            // An update that was written but not confirmed is reloaded, as after a create.
            var entity = _selectedEntity?.LogicalName;
            await ReportWriteFailureAsync(UpdateErrorTitle("column", ex), ex, "Metadata.EditColumn", entity,
                () => entity == null ? Task.FromResult(true) : LoadEntityDetailAsync(entity));
        }
    }

    /// <summary>
    /// Status text after a choice update. Base-language-only label notices are appended so a caller shown another
    /// language's label learns why the list still shows the old text.
    /// </summary>
    internal static string ChoiceUpdatedStatus(string name, MetadataLabelWriteResult? result)
        => UpdatedStatus("Choice", name, result);

    /// <summary>Appends the reload failure to an update's status, so it is not hidden by the success text.</summary>
    internal static string WithReloadOutcome(string status, string? entity, bool reloaded)
        => reloaded ? status : $"{status} Error loading {entity}";

    /// <summary>Status text after a label-writing update, with any base-language-only label notices appended.</summary>
    internal static string UpdatedStatus(string what, string name, MetadataLabelWriteResult? result)
    {
        var status = new System.Text.StringBuilder($"{what} updated: {name}");
        foreach (var notice in result?.ValidationMessages ?? [])
            status.Append(" Warning: ").Append(notice.Message);
        return status.ToString();
    }

    private async Task ExecuteUpdateGlobalChoiceAsync(UpdateGlobalChoiceRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            var labelResult = await service.UpdateGlobalChoiceAsync(request, reporter, ScreenCancellation);

            var entity = _selectedEntity?.LogicalName;
            var reloaded = entity == null || await LoadEntityDetailAsync(entity);

            // Set after the reload, which writes its own status, so a label notice stays visible; a failed reload
            // keeps its error in the line.
            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = WithReloadOutcome(ChoiceUpdatedStatus(request.Name, labelResult), entity, reloaded);
            });
        }
        catch (Exception ex)
        {
            // An update that was written but not confirmed is reloaded, as after a create.
            var entity = _selectedEntity?.LogicalName;
            await ReportWriteFailureAsync(UpdateErrorTitle("choice", ex), ex, "Metadata.EditChoice", entity,
                () => entity == null ? Task.FromResult(true) : LoadEntityDetailAsync(entity));
        }
    }

    private void EditSelectedItemDisplayName()
    {
        if (_detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var isGlobal = _detailTable.Table.Columns.Contains("Global")
            && _detailTable.Table.Rows[row]["Global"]?.ToString() == "\u2713";
        if (!isGlobal)
        {
            _statusLabel.Text = "Only global choices can be edited from this view.";
            return;
        }

        var optionSetName = _detailTable.Table.Columns.Contains("OptionSetName")
            ? _detailTable.Table.Rows[row]["OptionSetName"]?.ToString() ?? ""
            : "";

        if (string.IsNullOrWhiteSpace(optionSetName) || optionSetName == "\u2014")
        {
            _statusLabel.Text = "Cannot edit choice without a valid option set name.";
            return;
        }

        var globalOs = _globalOptionSets?.FirstOrDefault(
            os => os.Name.Equals(optionSetName, StringComparison.OrdinalIgnoreCase));
        var currentName = globalOs?.DisplayName ?? "";

        using var dialog = new EditPropertyDialog("Display Name", currentName, Session);
        Application.Run(dialog);

        if (dialog.UpdatedValue is { } newValue && newValue != currentName)
        {
            var solutionName = PromptForSolution();
            if (string.IsNullOrWhiteSpace(solutionName)) return;

            var request = new UpdateGlobalChoiceRequest
            {
                SolutionUniqueName = solutionName,
                Name = optionSetName,
                DisplayName = newValue
            };
            _statusLabel.Text = "Updating choice...";
            ErrorService.FireAndForget(ExecuteUpdateGlobalChoiceAsync(request), "Metadata.EditChoice");
        }
    }

    #endregion

    #region Delete Operations

    private void DeleteSelectedAttribute()
    {
        if (_selectedEntity == null || _detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var logicalName = _detailTable.Table.Rows[row]["LogicalName"]?.ToString() ?? "";

        ErrorService.FireAndForget(DeleteColumnAsync(_selectedEntity.LogicalName, logicalName), "Metadata.DeleteColumn");
    }

    private bool _confirmingDelete;

    /// <summary>
    /// Asks to confirm a metadata delete in the shared write confirmation (#1733): it names the environment, the
    /// profile and the environment's protection, Cancel is the default, and a protected or untyped environment needs
    /// the acknowledgement ticked. Returns false, and shows that nothing was deleted, unless the user confirms.
    /// </summary>
    private async Task<bool> ConfirmMetadataDeleteAsync(string itemType, string itemName)
    {
        if (_confirmingDelete) return false;
        _confirmingDelete = true;
        WriteConfirmationResult answer;
        try
        {
            answer = await ConfirmWriteAsync(
                $"Delete {itemType}",
                $"Delete {itemType.ToLowerInvariant()} '{itemName}'.",
                "Delete",
                ["The delete cannot be undone."]);
        }
        finally
        {
            _confirmingDelete = false;
        }

        if (!answer.Confirmed)
            Application.MainLoop?.Invoke(() => _statusLabel.Text = "Delete cancelled. Nothing was deleted.");
        return answer.Confirmed;
    }

    /// <summary>Asks, then deletes the column only on a confirmed answer.</summary>
    internal async Task DeleteColumnAsync(string entityLogicalName, string columnLogicalName)
    {
        if (!await ConfirmMetadataDeleteAsync("Column", columnLogicalName)) return;

        var request = new DeleteColumnRequest
        {
            EntityLogicalName = entityLogicalName,
            ColumnLogicalName = columnLogicalName
        };
        Application.MainLoop?.Invoke(() => _statusLabel.Text = "Deleting column...");
        await ExecuteDeleteColumnAsync(request);
    }

    private async Task ExecuteDeleteColumnAsync(DeleteColumnRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.DeleteColumnAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Column deleted: {request.ColumnLogicalName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            Application.MainLoop?.Invoke(() =>
            {
                ErrorService.ReportError("Failed to delete column", ex, "Metadata.DeleteColumn");
                _statusLabel.Text = $"Error: {ex.Message}";
            });
        }
    }

    private void DeleteSelectedRelationship()
    {
        if (_selectedEntity == null || _detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var schemaName = _detailTable.Table.Rows[row]["SchemaName"]?.ToString() ?? "";

        ErrorService.FireAndForget(DeleteRelationshipAsync(schemaName), "Metadata.DeleteRelationship");
    }

    /// <summary>Asks, then deletes the relationship only on a confirmed answer.</summary>
    internal async Task DeleteRelationshipAsync(string schemaName)
    {
        if (!await ConfirmMetadataDeleteAsync("Relationship", schemaName)) return;

        var request = new DeleteRelationshipRequest { SchemaName = schemaName };
        Application.MainLoop?.Invoke(() => _statusLabel.Text = "Deleting relationship...");
        await ExecuteDeleteRelationshipAsync(request);
    }

    private async Task ExecuteDeleteRelationshipAsync(DeleteRelationshipRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.DeleteRelationshipAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Relationship deleted: {request.SchemaName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            Application.MainLoop?.Invoke(() =>
            {
                ErrorService.ReportError("Failed to delete relationship", ex, "Metadata.DeleteRelationship");
                _statusLabel.Text = $"Error: {ex.Message}";
            });
        }
    }

    private void DeleteSelectedKey()
    {
        if (_selectedEntity == null || _detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var schemaName = _detailTable.Table.Rows[row]["SchemaName"]?.ToString() ?? "";

        ErrorService.FireAndForget(DeleteKeyAsync(_selectedEntity.LogicalName, schemaName), "Metadata.DeleteKey");
    }

    /// <summary>Asks, then deletes the key only on a confirmed answer.</summary>
    internal async Task DeleteKeyAsync(string entityLogicalName, string keyLogicalName)
    {
        if (!await ConfirmMetadataDeleteAsync("Key", keyLogicalName)) return;

        var request = new DeleteKeyRequest
        {
            EntityLogicalName = entityLogicalName,
            KeyLogicalName = keyLogicalName
        };
        Application.MainLoop?.Invoke(() => _statusLabel.Text = "Deleting key...");
        await ExecuteDeleteKeyAsync(request);
    }

    private async Task ExecuteDeleteKeyAsync(DeleteKeyRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.DeleteKeyAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Key deleted: {request.KeyLogicalName}";
            });

            await LoadEntityDetailAsync(_selectedEntity!.LogicalName);
        }
        catch (Exception ex)
        {
            Application.MainLoop?.Invoke(() =>
            {
                ErrorService.ReportError("Failed to delete key", ex, "Metadata.DeleteKey");
                _statusLabel.Text = $"Error: {ex.Message}";
            });
        }
    }

    private void DeleteSelectedChoice()
    {
        if (_selectedEntity == null || _detailTable.Table == null) return;
        var row = _detailTable.SelectedRow;
        if (row < 0 || row >= _detailTable.Table.Rows.Count) return;

        var optionSetName = _detailTable.Table.Rows[row]["OptionSetName"]?.ToString() ?? "";
        var isGlobal = _detailTable.Table.Rows[row]["Global"]?.ToString() == "\u2713";

        if (!isGlobal)
        {
            MessageBox.ErrorQuery("Not Supported", "Only global choices can be deleted from this view.", "OK");
            return;
        }

        ErrorService.FireAndForget(DeleteGlobalChoiceAsync(optionSetName), "Metadata.DeleteChoice");
    }

    /// <summary>Asks, then deletes the global choice only on a confirmed answer.</summary>
    internal async Task DeleteGlobalChoiceAsync(string optionSetName)
    {
        if (!await ConfirmMetadataDeleteAsync("Global Choice", optionSetName)) return;

        var request = new DeleteGlobalChoiceRequest { Name = optionSetName };
        Application.MainLoop?.Invoke(() => _statusLabel.Text = "Deleting global choice...");
        await ExecuteDeleteChoiceAsync(request);
    }

    private async Task ExecuteDeleteChoiceAsync(DeleteGlobalChoiceRequest request)
    {
        try
        {
            var reporter = new TuiMetadataAuthoringProgressReporter(_statusLabel);
            var provider = await GetProviderAsync(ScreenCancellation);
            var service = provider.GetRequiredService<IMetadataAuthoringService>();
            await service.DeleteGlobalChoiceAsync(request, reporter, ScreenCancellation);

            Application.MainLoop?.Invoke(() =>
            {
                _statusLabel.Text = $"Global choice deleted: {request.Name}";
            });

            if (_selectedEntity != null)
            {
                await LoadEntityDetailAsync(_selectedEntity.LogicalName);
            }
        }
        catch (Exception ex)
        {
            Application.MainLoop?.Invoke(() =>
            {
                ErrorService.ReportError("Failed to delete global choice", ex, "Metadata.DeleteChoice");
                _statusLabel.Text = $"Error: {ex.Message}";
            });
        }
    }

    #endregion

    #region Data Loading

    /// <summary>Loads the entity list; false when the load failed (its error is reported and shown).</summary>
    private async Task<bool> LoadEntitiesAsync()
    {
        if (string.IsNullOrEmpty(EnvironmentUrl))
        {
            Application.MainLoop.Invoke(() =>
            {
                _statusLabel.Text = "No environment selected. Use the status bar to connect.";
            });
            return false;
        }

        var oldCts = _loadCts;
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(ScreenCancellation);
        oldCts?.Cancel();
        oldCts?.Dispose();
        var ct = _loadCts.Token;

        try
        {
            Application.MainLoop.Invoke(() =>
            {
                _statusLabel.Text = "Loading entities...";
            });

            var provider = await GetProviderAsync(ct);
            var metadataService = provider.GetRequiredService<IMetadataQueryService>();
            var entities = await metadataService.GetEntitiesAsync(cancellationToken: ct);

            ct.ThrowIfCancellationRequested();

            Application.MainLoop.Invoke(() =>
            {
                _allEntities = entities.OrderBy(e => e.LogicalName).ToList();
                _selectedEntity = null;
                _globalOptionSets = null;
                _lastSelectedIndex = -1;
                ApplyFilterOnUiThread();
            });
            return true;
        }
        catch (OperationCanceledException) { /* screen closing or superseded */ return true; }
        catch (Exception ex)
        {
            Application.MainLoop.Invoke(() =>
            {
                ErrorService.ReportError("Failed to load entities", ex, "Metadata.LoadEntities");
                _statusLabel.Text = "Error loading entities";
            });
            return false;
        }
    }

    /// <summary>Loads the entity detail; false when the load failed (its error is reported and shown).</summary>
    private async Task<bool> LoadEntityDetailAsync(string logicalName)
    {
        var oldCts = _loadCts;
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(ScreenCancellation);
        oldCts?.Cancel();
        oldCts?.Dispose();
        var ct = _loadCts.Token;

        try
        {
            Application.MainLoop.Invoke(() =>
            {
                _statusLabel.Text = $"Loading {logicalName}...";
            });

            var provider = await GetProviderAsync(ct);
            var metadataService = provider.GetRequiredService<IMetadataQueryService>();

            var (entity, globalOptionSets) = await metadataService.GetEntityWithGlobalOptionSetsAsync(
                logicalName, includeGlobalOptionSets: true, ct);

            ct.ThrowIfCancellationRequested();

            Application.MainLoop.Invoke(() =>
            {
                _selectedEntity = entity;
                _globalOptionSets = globalOptionSets;
                RefreshDetailTable();
                UpdateStatusLabel();
            });
            return true;
        }
        catch (OperationCanceledException) { /* screen closing or superseded */ return true; }
        catch (Exception ex)
        {
            Application.MainLoop.Invoke(() =>
            {
                ErrorService.ReportError($"Failed to load entity: {logicalName}", ex, "Metadata.LoadEntity");
                _statusLabel.Text = $"Error loading {logicalName}";
            });
            return false;
        }
    }

    #endregion

    #region Filtering

    private void OnSearchTextChanged(NStack.ustring _)
    {
        if (_filterDebounceToken != null && Application.MainLoop != null)
        {
            Application.MainLoop.RemoveTimeout(_filterDebounceToken);
            _filterDebounceToken = null;
        }

        if (Application.MainLoop != null)
        {
            _filterDebounceToken = Application.MainLoop.AddTimeout(
                TimeSpan.FromMilliseconds(FilterDebounceMs),
                _ =>
                {
                    _filterDebounceToken = null;
                    ApplyFilterOnUiThread();
                    return false;
                });
        }
    }

    private void ApplyFilterOnUiThread()
    {
        var filterText = _searchField.Text?.ToString() ?? "";

        if (string.IsNullOrWhiteSpace(filterText))
        {
            _filteredEntities = new List<EntitySummary>(_allEntities);
        }
        else
        {
            _filteredEntities = _allEntities
                .Where(e => e.LogicalName.Contains(filterText, StringComparison.OrdinalIgnoreCase)
                    || e.DisplayName.Contains(filterText, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var displayNames = _filteredEntities
            .Select(e =>
            {
                var prefix = e.IsCustomEntity ? "\u25c6 " : "  ";
                return $"{prefix}{e.LogicalName}";
            })
            .ToList();

        _lastSelectedIndex = -1;
        _entityList.SetSource(displayNames);
        UpdateStatusLabel();
    }

    #endregion

    #region Entity Selection

    private void OnEntitySelectionChanged(ListViewItemEventArgs args)
    {
        var index = args.Item;
        if (index < 0 || index >= _filteredEntities.Count) return;
        if (index == _lastSelectedIndex) return;
        _lastSelectedIndex = index;

        var entity = _filteredEntities[index];
        ErrorService.FireAndForget(LoadEntityDetailAsync(entity.LogicalName), "Metadata.SelectEntity");
    }

    #endregion

    #region Tab Switching

    private void SwitchTab(int tabIndex)
    {
        if (tabIndex == _activeTabIndex) return;
        _activeTabIndex = tabIndex;

        for (int i = 0; i < _tabButtons.Length; i++)
        {
            _tabButtons[i].ColorScheme = i == _activeTabIndex
                ? TuiColorPalette.TabActive
                : TuiColorPalette.TabInactive;
        }

        UpdateActionBarVisibility();
        RefreshDetailTable();
    }

    #endregion

    #region Detail Table Population

    private void RefreshDetailTable()
    {
        if (_selectedEntity == null)
        {
            (_detailTable.Table as IDisposable)?.Dispose();
            _detailTable.Table = new System.Data.DataTable();
            return;
        }

        var dt = _activeTabIndex switch
        {
            0 => BuildAttributesTable(),
            1 => BuildRelationshipsTable(),
            2 => BuildKeysTable(),
            3 => BuildPrivilegesTable(),
            4 => BuildChoicesTable(),
            _ => new System.Data.DataTable()
        };

        (_detailTable.Table as IDisposable)?.Dispose();
        _detailTable.Table = dt;
    }

    private System.Data.DataTable BuildAttributesTable()
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("LogicalName", typeof(string));
        dt.Columns.Add("DisplayName", typeof(string));
        dt.Columns.Add("Type", typeof(string));
        dt.Columns.Add("Required", typeof(string));
        dt.Columns.Add("Custom", typeof(string));
        dt.Columns.Add("MaxLength", typeof(string));

        foreach (var attr in _selectedEntity!.Attributes.OrderBy(a => a.LogicalName))
        {
            // #1368 "mark, don't mask": auxiliary companions have no display name of
            // their own \u2014 show what they extend instead of a blank cell.
            var displayName = attr.AttributeOf != null && string.IsNullOrEmpty(attr.DisplayName)
                ? $"aux of {attr.AttributeOf}"
                : attr.DisplayName;

            dt.Rows.Add(
                attr.LogicalName,
                displayName,
                attr.AttributeType,
                attr.RequiredLevel ?? "\u2014",
                attr.IsCustomAttribute ? "\u2713" : "\u2014",
                attr.MaxLength?.ToString() ?? "\u2014");
        }

        return dt;
    }

    private System.Data.DataTable BuildRelationshipsTable()
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("SchemaName", typeof(string));
        dt.Columns.Add("Type", typeof(string));
        dt.Columns.Add("RelatedEntity", typeof(string));
        dt.Columns.Add("LookupField", typeof(string));
        dt.Columns.Add("CascadeDelete", typeof(string));

        // One-to-Many
        foreach (var rel in _selectedEntity!.OneToManyRelationships.OrderBy(r => r.SchemaName))
        {
            dt.Rows.Add(
                rel.SchemaName,
                "1:N",
                rel.ReferencingEntity,
                rel.ReferencingAttribute,
                rel.CascadeDelete ?? "\u2014");
        }

        // Many-to-One
        foreach (var rel in _selectedEntity.ManyToOneRelationships.OrderBy(r => r.SchemaName))
        {
            dt.Rows.Add(
                rel.SchemaName,
                "N:1",
                rel.ReferencedEntity,
                rel.ReferencingAttribute,
                rel.CascadeDelete ?? "\u2014");
        }

        // Many-to-Many
        foreach (var rel in _selectedEntity.ManyToManyRelationships.OrderBy(r => r.SchemaName))
        {
            var relatedEntity = rel.Entity1LogicalName == _selectedEntity.LogicalName
                ? rel.Entity2LogicalName
                : rel.Entity1LogicalName;

            dt.Rows.Add(
                rel.SchemaName,
                "N:N",
                relatedEntity,
                rel.IntersectEntityName,
                "\u2014");
        }

        return dt;
    }

    private System.Data.DataTable BuildKeysTable()
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("DisplayName", typeof(string));
        dt.Columns.Add("SchemaName", typeof(string));
        dt.Columns.Add("KeyAttributes", typeof(string));
        dt.Columns.Add("IndexStatus", typeof(string));

        foreach (var key in _selectedEntity!.Keys.OrderBy(k => k.SchemaName))
        {
            dt.Rows.Add(
                key.DisplayName,
                key.SchemaName,
                string.Join(", ", key.KeyAttributes),
                key.EntityKeyIndexStatus ?? "\u2014");
        }

        return dt;
    }

    private System.Data.DataTable BuildPrivilegesTable()
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("Name", typeof(string));
        dt.Columns.Add("Type", typeof(string));
        dt.Columns.Add("Basic", typeof(string));
        dt.Columns.Add("Local", typeof(string));
        dt.Columns.Add("Deep", typeof(string));
        dt.Columns.Add("Global", typeof(string));

        foreach (var priv in _selectedEntity!.Privileges.OrderBy(p => p.Name))
        {
            dt.Rows.Add(
                priv.Name,
                priv.PrivilegeType,
                priv.CanBeBasic ? "\u2713" : "\u2014",
                priv.CanBeLocal ? "\u2713" : "\u2014",
                priv.CanBeDeep ? "\u2713" : "\u2014",
                priv.CanBeGlobal ? "\u2713" : "\u2014");
        }

        return dt;
    }

    private System.Data.DataTable BuildChoicesTable()
    {
        var dt = new System.Data.DataTable();
        dt.Columns.Add("AttributeName", typeof(string));
        dt.Columns.Add("OptionSetName", typeof(string));
        dt.Columns.Add("Global", typeof(string));
        dt.Columns.Add("ValuesCount", typeof(int));

        var choiceAttributes = _selectedEntity!.Attributes
            .Where(a => a.OptionSetName != null)
            .OrderBy(a => a.LogicalName)
            .ToList();

        foreach (var attr in choiceAttributes)
        {
            var valueCount = 0;
            if (attr.Options != null)
            {
                valueCount = attr.Options.Count;
            }
            else if (attr.IsGlobalOptionSet && _globalOptionSets != null)
            {
                var globalOs = _globalOptionSets.FirstOrDefault(
                    os => os.Name.Equals(attr.OptionSetName, StringComparison.OrdinalIgnoreCase));
                if (globalOs != null)
                {
                    valueCount = globalOs.Options.Count;
                }
            }

            dt.Rows.Add(
                attr.LogicalName,
                attr.OptionSetName ?? "\u2014",
                attr.IsGlobalOptionSet ? "\u2713" : "\u2014",
                valueCount);
        }

        return dt;
    }

    #endregion

    #region Status and Navigation

    private void UpdateStatusLabel()
    {
        var entityCount = _filteredEntities.Count;
        var parts = new List<string> { $"{entityCount} entit{(entityCount != 1 ? "ies" : "y")}" };

        if (_selectedEntity != null)
        {
            parts.Add($"Selected: {_selectedEntity.LogicalName} ({_selectedEntity.Attributes.Count} attributes)");
        }

        _statusLabel.Text = string.Join(" | ", parts);
    }

    private void OpenInMaker()
    {
        if (EnvironmentUrl == null)
        {
            ErrorService.ReportError("No environment URL available");
            return;
        }

        var url = EnvironmentUrl;
        if (_selectedEntity != null)
        {
            url = DataverseUrlBuilder.BuildEntityListUrl(EnvironmentUrl, _selectedEntity.LogicalName);
        }

        using var dialog = new Dialog("Open in Maker", new Button("OK", is_default: true))
        {
            Width = 70,
            Height = 7
        };
        dialog.Add(new Label { X = 1, Y = 1, Text = "Open this URL in your browser:" });
        dialog.Add(new Label { X = 1, Y = 2, Text = url });
        Application.Run(dialog);
    }

    #endregion

    protected override void OnDispose()
    {
        _searchField.TextChanged -= OnSearchTextChanged;
        _entityList.SelectedItemChanged -= OnEntitySelectionChanged;
        for (int i = 0; i < _tabButtons.Length; i++)
        {
            _tabButtons[i].Clicked -= _tabClickHandlers[i];
        }
        _newButton.Clicked -= _newClickHandler;
        _editButton.Clicked -= _editClickHandler;
        _deleteButton.Clicked -= _deleteClickHandler;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        if (_filterDebounceToken != null)
        {
            Application.MainLoop?.RemoveTimeout(_filterDebounceToken);
        }
    }
}
