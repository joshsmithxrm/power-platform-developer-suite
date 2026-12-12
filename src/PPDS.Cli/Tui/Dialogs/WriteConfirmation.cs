using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Environment;

namespace PPDS.Cli.Tui.Dialogs;

/// <summary>
/// The environment a TUI write goes to, as its confirmation names it: the environment, the profile it runs as, and
/// the write protection the environment's saved type gives it (the rule every writer uses,
/// <see cref="WriteProtectionResolver"/>).
/// </summary>
internal sealed record WriteTarget(
    string EnvironmentUrl,
    string? EnvironmentName,
    string? ProfileName,
    EnvironmentType Type,
    ProtectionLevel Protection,
    bool ProtectionUnreadable = false)
{
    /// <summary>
    /// An environment whose protection is Production or Test, or that has no saved type, needs an explicit
    /// acknowledgement before a write, as the CLI needs <c>--confirm-env</c>; one with Development protection (any
    /// saved type other than Production, unless its protection is set) needs only the confirmation itself.
    /// </summary>
    public bool RequiresAcknowledgement => Protection != ProtectionLevel.Development;

    /// <summary>
    /// Reads the environment's saved type and protection. If the configuration cannot be read, the target is
    /// treated as Production, so the write still needs the acknowledgement (fail closed).
    /// </summary>
    public static async Task<WriteTarget> ResolveAsync(
        IEnvironmentConfigService configService,
        string environmentUrl,
        string? environmentName,
        string? profileName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentUrl);

        try
        {
            var config = await configService.GetConfigAsync(environmentUrl, cancellationToken).ConfigureAwait(false);
            return new WriteTarget(
                environmentUrl,
                string.IsNullOrWhiteSpace(environmentName) ? config?.Label : environmentName,
                profileName,
                config?.Type ?? EnvironmentType.Unknown,
                WriteProtectionResolver.ResolveForConfirmation(config));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new WriteTarget(environmentUrl, environmentName, profileName,
                EnvironmentType.Unknown, ProtectionLevel.Production, ProtectionUnreadable: true);
        }
    }

    /// <summary>"Name (url)", or the URL alone when there is no name.</summary>
    public string DescribeEnvironment()
        => string.IsNullOrWhiteSpace(EnvironmentName) ? EnvironmentUrl : $"{EnvironmentName} ({EnvironmentUrl})";

    /// <summary>The profile line; a screen bound to no named profile runs as the active profile.</summary>
    public string DescribeProfile()
        => string.IsNullOrWhiteSpace(ProfileName) ? "(active profile)" : ProfileName;

    /// <summary>How the environment is protected, in words.</summary>
    public string DescribeProtection()
    {
        if (ProtectionUnreadable)
            return "unknown (the environment configuration could not be read), treated as Production";
        if (Type == EnvironmentType.Unknown)
            return $"no saved type, treated as {Protection}";
        return Type.ToString() == Protection.ToString()
            ? Protection.ToString()
            : $"{Type} (protection: {Protection})";
    }

    /// <summary>The text of the acknowledgement check box.</summary>
    public string AcknowledgementText => Type == EnvironmentType.Unknown || ProtectionUnreadable
        ? "I understand this writes to an environment treated as Production"
        : $"I understand this writes to a {Protection} environment";
}

/// <summary>What a TUI write confirmation asks.</summary>
/// <param name="Title">The dialog title.</param>
/// <param name="Summary">What will change, in one sentence.</param>
/// <param name="Target">The environment and profile the write goes to.</param>
/// <param name="ConfirmLabel">The label of the button that performs the write.</param>
/// <param name="Details">Further lines (counts, the statement, what is not removed).</param>
/// <param name="OptionLabel">An extra, off-by-default choice that widens the write (for example a cascade).</param>
internal sealed record WriteConfirmationRequest(
    string Title,
    string Summary,
    WriteTarget Target,
    string ConfirmLabel,
    IReadOnlyList<string>? Details = null,
    string? OptionLabel = null);

/// <summary>The answer to a write confirmation.</summary>
/// <param name="Confirmed">True only when the user pressed the confirm button (and acknowledged, where required).</param>
/// <param name="OptionSelected">True when the user ticked the extra option; always false when not confirmed.</param>
internal readonly record struct WriteConfirmationResult(bool Confirmed, bool OptionSelected)
{
    public static WriteConfirmationResult Cancelled => new(false, false);
}

/// <summary>Asks the user to confirm a write. The terminal implementation is <see cref="WriteConfirmationDialog"/>.</summary>
internal interface IWriteConfirmationPrompt
{
    /// <summary>
    /// Shows the confirmation on the UI thread and completes with the answer. Any thread may call it; when there is
    /// no UI to ask, the answer is Cancel, so nothing is written unasked.
    /// </summary>
    Task<WriteConfirmationResult> AskAsync(WriteConfirmationRequest request);
}

/// <summary>
/// The state and rules of a write confirmation, free of Terminal.Gui: Cancel is the first and the default button,
/// so Enter on a fresh dialog cancels; the extra option is off until ticked; a protected environment needs the
/// acknowledgement before the confirm button does anything.
/// </summary>
internal sealed class WriteConfirmationModel
{
    /// <summary>Index of the Cancel button: the first button, focused and default.</summary>
    public const int CancelButtonIndex = 0;

    /// <summary>Index of the button that performs the write.</summary>
    public const int ConfirmButtonIndex = 1;

    private WriteConfirmationResult? _result;

    public WriteConfirmationModel(WriteConfirmationRequest request)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
    }

    public WriteConfirmationRequest Request { get; }

    /// <summary>The button Enter presses on a fresh dialog.</summary>
    public int DefaultButtonIndex => CancelButtonIndex;

    /// <summary>The buttons in display order.</summary>
    public IReadOnlyList<string> ButtonLabels => ["Cancel", Request.ConfirmLabel];

    public bool HasOption => !string.IsNullOrEmpty(Request.OptionLabel);

    /// <summary>The extra option; off by default.</summary>
    public bool OptionSelected { get; set; }

    public bool RequiresAcknowledgement => Request.Target.RequiresAcknowledgement;

    /// <summary>The acknowledgement; off by default.</summary>
    public bool Acknowledged { get; set; }

    /// <summary>A hint shown after the confirm button was pressed without the acknowledgement.</summary>
    public string? Hint { get; private set; }

    /// <summary>Whether the dialog has an answer and closes.</summary>
    public bool IsClosed => _result.HasValue;

    /// <summary>The answer: cancelled until the user confirms.</summary>
    public WriteConfirmationResult Result => _result ?? WriteConfirmationResult.Cancelled;

    /// <summary>The message: what changes, where, as whom.</summary>
    public string Message
    {
        get
        {
            var target = Request.Target;
            var lines = new List<string>
            {
                Request.Summary,
                "",
                $"Environment: {target.DescribeEnvironment()}",
                $"Profile:     {target.DescribeProfile()}",
                $"Protection:  {target.DescribeProtection()}",
            };
            if (Request.Details is { Count: > 0 } details)
            {
                lines.Add("");
                lines.AddRange(details);
            }
            return string.Join("\n", lines);
        }
    }

    /// <summary>Presses a button. Returns true when the dialog closes.</summary>
    public bool Press(int buttonIndex)
    {
        if (buttonIndex == ConfirmButtonIndex)
        {
            if (RequiresAcknowledgement && !Acknowledged)
            {
                Hint = "Tick the acknowledgement first, or press Cancel.";
                return false;
            }
            _result = new WriteConfirmationResult(true, HasOption && OptionSelected);
            return true;
        }

        _result = WriteConfirmationResult.Cancelled;
        return true;
    }
}
