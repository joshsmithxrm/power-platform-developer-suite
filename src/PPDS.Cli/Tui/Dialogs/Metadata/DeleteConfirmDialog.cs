using Terminal.Gui;

namespace PPDS.Cli.Tui.Dialogs.Metadata;

/// <summary>
/// Simple confirmation dialog for delete operations, with optional dependency summary.
/// </summary>
internal sealed class DeleteConfirmDialog : TuiDialog
{
    private bool _confirmed;

    /// <summary>
    /// Gets whether the user confirmed the deletion.
    /// </summary>
    public bool Confirmed => _confirmed;

    public DeleteConfirmDialog(string itemType, string itemName, string? dependencySummary = null, InteractiveSession? session = null)
        : base($"Delete {itemType}", session)
    {
        Width = 60;
        Height = dependencySummary != null ? 12 : 8;

        int y = 1;
        Add(new Label($"Are you sure you want to delete {itemType.ToLowerInvariant()}:") { X = 1, Y = y });
        y++;
        Add(new Label(itemName) { X = 3, Y = y });

        if (dependencySummary != null)
        {
            y += 2;
            Add(new Label("Dependencies:") { X = 1, Y = y });
            y++;
            Add(new Label(dependencySummary) { X = 3, Y = y, Width = Dim.Fill(2) });
        }

        YesButton = new Button("_Yes") { X = Pos.Center() - 8, Y = Pos.AnchorEnd(1) };
        YesButton.Clicked += () =>
        {
            _confirmed = true;
            Application.RequestStop();
        };

        // No is added first, so it takes focus, and is the default button: Enter on a fresh dialog keeps the item (#1733).
        NoButton = new Button("_No", is_default: true) { X = Pos.Center() + 3, Y = Pos.AnchorEnd(1) };
        NoButton.Clicked += () => Application.RequestStop();

        Add(NoButton, YesButton);
    }

    internal Button YesButton { get; }

    internal Button NoButton { get; }
}
