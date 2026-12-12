using FluentAssertions;
using PPDS.Auth.Profiles;
using PPDS.Cli.Tui.Dialogs;
using Terminal.Gui;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Dialogs;

/// <summary>
/// Serializes tests that start Terminal.Gui's process-global <see cref="Application"/> with the fake driver.
/// </summary>
[CollectionDefinition(nameof(TerminalGuiApplicationCollection), DisableParallelization = true)]
public class TerminalGuiApplicationCollection
{
}

/// <summary>
/// Drives the TUI write confirmation in a real Terminal.Gui dialog (fake driver) the way the application routes a
/// key: hot key, then the focused view, then cold key (default button). #1733.
/// </summary>
[Collection(nameof(TerminalGuiApplicationCollection))]
[Trait("Category", "TuiUnit")]
public sealed class WriteConfirmationDialogTests : IDisposable
{
    public WriteConfirmationDialogTests()
    {
        Application.Init(new FakeDriver());
    }

    public void Dispose()
    {
        Application.Shutdown();
    }

    private static WriteTarget Target(ProtectionLevel protection, EnvironmentType type = EnvironmentType.Development)
        => new("https://org.crm.dynamics.com", "Contoso Dev", "dev-profile", type, protection);

    private static WriteConfirmationRequest Request(WriteTarget target, string? option = null)
        => new("Confirm Unregister", "Unregister assembly 'Contoso.Plugins'.", target, "Unregister",
            ["Only the assembly is removed."], option);

    private static bool SendKey(Toplevel top, Key key)
    {
        var ke = new KeyEvent(key, new KeyModifiers());
        return top.ProcessHotKey(ke) || top.ProcessKey(ke) || top.ProcessColdKey(ke);
    }

    private static (WriteConfirmationDialog Dialog, Application.RunState State) Open(WriteConfirmationRequest request)
    {
        var dialog = new WriteConfirmationDialog(request);
        var state = Application.Begin(dialog);
        return (dialog, state);
    }

    /// <summary>
    /// Why the button order matters (#1733): the dialogs this replaced were built like
    /// <c>MessageBox.Query(title, message, "Execute", "Cancel")</c>, which makes the first button the default and
    /// focuses it, so Enter on a fresh dialog ran the write. Rebuilt here the way MessageBox builds it.
    /// </summary>
    [Fact]
    public void ActionButtonFirst_AsTheOldDialogsWere_EnterRunsTheAction()
    {
        var pressed = -1;
        var execute = new Button("Execute", is_default: true);
        var cancel = new Button("Cancel", is_default: false);
        execute.Clicked += () => pressed = 0;
        cancel.Clicked += () => pressed = 1;
        var dialog = new Dialog("Confirm DML Operation", 60, 8, execute, cancel);
        var state = Application.Begin(dialog);

        SendKey(dialog, Key.Enter);

        pressed.Should().Be(0, "Enter pressed the first (action) button");
        Application.End(state);
        dialog.Dispose();
    }

    /// <summary>
    /// Why the old plugin unregister never ran (#1733): it showed its confirmation inside
    /// <c>Application.MainLoop.Invoke</c> and read the answer on the next line. Invoke queues the action for a later
    /// loop iteration, so the answer was still "no" when read and the method returned before the dialog appeared.
    /// </summary>
    [Fact]
    public void MainLoopInvoke_RunsLater_NotBeforeTheNextLine()
    {
        var ran = false;

        Application.MainLoop.Invoke(() => ran = true);

        ran.Should().BeFalse();
    }

    [Fact]
    public void Enter_OnAFreshDialog_Cancels()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Development)));

        dialog.MostFocused.Should().BeSameAs(dialog.CancelButton);
        dialog.CancelButton.IsDefault.Should().BeTrue();
        dialog.ConfirmButton.IsDefault.Should().BeFalse();

        SendKey(dialog, Key.Enter);

        dialog.Model.IsClosed.Should().BeTrue();
        dialog.Result.Confirmed.Should().BeFalse();
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void Enter_WhileTheOptionHasFocus_StillCancels()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Development), "Also remove child registrations"));
        dialog.OptionCheckBox!.SetFocus();

        SendKey(dialog, Key.Enter);

        dialog.Result.Confirmed.Should().BeFalse();
        dialog.Model.IsClosed.Should().BeTrue();
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void Escape_Cancels()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Development)));

        // The dialog closes itself on Escape; nothing was confirmed, so the answer is Cancel.
        SendKey(dialog, Key.Esc).Should().BeTrue();

        dialog.Result.Confirmed.Should().BeFalse();
        dialog.Result.OptionSelected.Should().BeFalse();
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void ConfirmButton_OnDevelopment_Confirms_WithoutTheOption()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Development), "Also remove child registrations"));

        dialog.AcknowledgementCheckBox.Should().BeNull();
        dialog.OptionCheckBox!.Checked.Should().BeFalse();
        dialog.ConfirmButton.SetFocus();
        SendKey(dialog, Key.Enter);

        dialog.Result.Should().Be(new WriteConfirmationResult(true, false));
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void Option_IsReportedOnlyWhenTicked()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Development), "Also remove child registrations"));

        dialog.OptionCheckBox!.SetFocus();
        SendKey(dialog, (Key)' ');
        dialog.OptionCheckBox.Checked.Should().BeTrue();
        dialog.ConfirmButton.SetFocus();
        SendKey(dialog, Key.Enter);

        dialog.Result.Should().Be(new WriteConfirmationResult(true, true));
        Application.End(state);
        dialog.Dispose();
    }

    [Theory]
    [InlineData(ProtectionLevel.Production, EnvironmentType.Production)]
    [InlineData(ProtectionLevel.Test, EnvironmentType.Sandbox)]
    [InlineData(ProtectionLevel.Production, EnvironmentType.Unknown)]
    public void ProtectedEnvironment_ConfirmWithoutAcknowledgement_DoesNotConfirm(ProtectionLevel protection, EnvironmentType type)
    {
        var (dialog, state) = Open(Request(Target(protection, type)));

        dialog.AcknowledgementCheckBox.Should().NotBeNull();
        dialog.ConfirmButton.SetFocus();
        SendKey(dialog, Key.Enter);

        dialog.Model.IsClosed.Should().BeFalse();
        dialog.Result.Confirmed.Should().BeFalse();

        dialog.AcknowledgementCheckBox!.SetFocus();
        SendKey(dialog, (Key)' ');
        dialog.ConfirmButton.SetFocus();
        SendKey(dialog, Key.Enter);

        dialog.Model.IsClosed.Should().BeTrue();
        dialog.Result.Confirmed.Should().BeTrue();
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void MetadataDelete_EnterOnAFreshDialog_KeepsTheItem()
    {
        var dialog = new PPDS.Cli.Tui.Dialogs.Metadata.DeleteConfirmDialog("Column", "new_amount");
        var state = Application.Begin(dialog);

        dialog.MostFocused.Should().BeSameAs(dialog.NoButton);
        SendKey(dialog, Key.Enter);
        dialog.Confirmed.Should().BeFalse();

        dialog.YesButton.SetFocus();
        SendKey(dialog, Key.Enter);
        dialog.Confirmed.Should().BeTrue();
        Application.End(state);
        dialog.Dispose();
    }

    /// <summary>
    /// Guard, unchanged by #1733: the trace delete dialog opens on its mode choice and has no default button, so
    /// Enter on a fresh dialog deletes nothing.
    /// </summary>
    [Fact]
    public void TraceDelete_EnterOnAFreshDialog_DeletesNothing()
    {
        var dialog = new TraceDeleteDialog(25);
        var state = Application.Begin(dialog);

        SendKey(dialog, Key.Enter);

        dialog.Result.Should().BeNull();
        Application.End(state);
        dialog.Dispose();
    }

    [Fact]
    public void Message_NamesEnvironmentProfileAndProtection()
    {
        var (dialog, state) = Open(Request(Target(ProtectionLevel.Production, EnvironmentType.Unknown)));

        var message = dialog.Model.Message;
        message.Should().Contain("Unregister assembly 'Contoso.Plugins'.");
        message.Should().Contain("Environment: Contoso Dev (https://org.crm.dynamics.com)");
        message.Should().Contain("Profile:     dev-profile");
        message.Should().Contain("no saved type, treated as Production");
        message.Should().Contain("Only the assembly is removed.");
        Application.End(state);
        dialog.Dispose();
    }
}
