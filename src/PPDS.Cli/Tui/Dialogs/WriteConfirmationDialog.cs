using Terminal.Gui;

namespace PPDS.Cli.Tui.Dialogs;

/// <summary>
/// The confirmation every TUI write shows before it runs (#1733): it names the environment, the profile and what
/// will change; Cancel is the first, focused and default button, so Enter on a fresh dialog cancels; an option that
/// widens the write (a cascade) is a separate check box, off by default; an environment whose protection is Production
/// or Test, or that has no saved type, needs the acknowledgement ticked before the confirm button does anything.
/// </summary>
internal sealed class WriteConfirmationDialog : TuiDialog
{
    private const int MinWidth = 56;
    private const int MaxWidth = 110;

    private readonly WriteConfirmationModel _model;
    private readonly Label _hintLabel;

    /// <summary>The Cancel button (first, default).</summary>
    internal Button CancelButton { get; }

    /// <summary>The button that performs the write.</summary>
    internal Button ConfirmButton { get; }

    /// <summary>The extra option, or null when the request has none.</summary>
    internal CheckBox? OptionCheckBox { get; }

    /// <summary>The acknowledgement, or null when the environment does not need one.</summary>
    internal CheckBox? AcknowledgementCheckBox { get; }

    /// <summary>The answer once the dialog has closed; cancelled otherwise.</summary>
    public WriteConfirmationResult Result => _model.Result;

    internal WriteConfirmationModel Model => _model;

    public WriteConfirmationDialog(WriteConfirmationRequest request, InteractiveSession? session = null)
        : base(request.Title, session)
    {
        _model = new WriteConfirmationModel(request);

        var message = _model.Message;
        var messageLines = message.Split('\n');
        var longest = messageLines.Max(l => l.Length);
        if (_model.HasOption) longest = Math.Max(longest, request.OptionLabel!.Length + 6);
        if (_model.RequiresAcknowledgement) longest = Math.Max(longest, request.Target.AcknowledgementText.Length + 6);
        Width = Math.Clamp(longest + 4, MinWidth, MaxWidth);

        var y = 0;
        Add(new Label(message) { X = 1, Y = y, Width = Dim.Fill(1), Height = messageLines.Length });
        y += messageLines.Length + 1;

        if (_model.HasOption)
        {
            OptionCheckBox = new CheckBox(request.OptionLabel!, false) { X = 1, Y = y };
            OptionCheckBox.Toggled += _ => _model.OptionSelected = OptionCheckBox.Checked;
            Add(OptionCheckBox);
            y++;
        }

        if (_model.RequiresAcknowledgement)
        {
            AcknowledgementCheckBox = new CheckBox(request.Target.AcknowledgementText, false) { X = 1, Y = y };
            AcknowledgementCheckBox.Toggled += _ => _model.Acknowledged = AcknowledgementCheckBox.Checked;
            Add(AcknowledgementCheckBox);
            y++;
        }

        _hintLabel = new Label("") { X = 1, Y = y, Width = Dim.Fill(1) };
        Add(_hintLabel);
        y++;

        Height = y + 4;

        // Cancel first: Terminal.Gui presses the focused button on Enter, and the first button takes focus; Cancel
        // is also the default button, so Enter cancels wherever focus starts (#1733).
        CancelButton = new Button(_model.ButtonLabels[WriteConfirmationModel.CancelButtonIndex], is_default: true);
        CancelButton.Clicked += () => Press(WriteConfirmationModel.CancelButtonIndex);
        ConfirmButton = new Button(_model.ButtonLabels[WriteConfirmationModel.ConfirmButtonIndex], is_default: false);
        ConfirmButton.Clicked += () => Press(WriteConfirmationModel.ConfirmButtonIndex);
        AddButton(CancelButton);
        AddButton(ConfirmButton);

        Loaded += () => CancelButton.SetFocus();
    }

    private void Press(int index)
    {
        if (_model.Press(index))
        {
            Application.RequestStop(this);
            return;
        }

        _hintLabel.Text = _model.Hint ?? string.Empty;
        AcknowledgementCheckBox?.SetFocus();
    }

    /// <summary>Shows the confirmation and returns the answer. Call on the UI thread.</summary>
    public static WriteConfirmationResult Ask(WriteConfirmationRequest request, InteractiveSession? session = null)
    {
        using var dialog = new WriteConfirmationDialog(request, session);
        Application.Run(dialog);
        return dialog.Result;
    }
}

/// <summary>The terminal prompt: runs <see cref="WriteConfirmationDialog"/>.</summary>
internal sealed class TerminalWriteConfirmationPrompt : IWriteConfirmationPrompt
{
    private readonly InteractiveSession? _session;

    public TerminalWriteConfirmationPrompt(InteractiveSession? session) => _session = session;

    public Task<WriteConfirmationResult> AskAsync(WriteConfirmationRequest request)
    {
        var mainLoop = Application.MainLoop;
        if (mainLoop is null)
            return Task.FromResult(WriteConfirmationResult.Cancelled);

        var answer = new TaskCompletionSource<WriteConfirmationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        mainLoop.Invoke(() =>
        {
            try
            {
                answer.TrySetResult(WriteConfirmationDialog.Ask(request, _session));
            }
            catch (Exception ex)
            {
                answer.TrySetException(ex);
            }
        });
        return answer.Task;
    }
}
