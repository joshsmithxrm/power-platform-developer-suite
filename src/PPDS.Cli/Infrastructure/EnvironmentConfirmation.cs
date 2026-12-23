using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// How a command that writes gets the user's confirmation of a protected environment (#1015): from <c>--confirm-env</c>,
/// or by asking at a terminal. <see cref="IEnvironmentConfirmationService"/> decides what is protected and whether the
/// address matches.
/// </summary>
internal static class EnvironmentConfirmation
{
    /// <summary>Whether somebody can see the question and answer it. Replaceable in tests.</summary>
    internal static Func<bool> CanAsk { get; set; } = () =>
        SomebodyCanAnswer(Console.IsInputRedirected, Console.IsErrorRedirected, System.Environment.GetEnvironmentVariable);

    /// <summary>
    /// The question is on standard error and the answer comes from standard input, so both have to be a terminal. Some
    /// build servers give a job a terminal that nobody is at, so the variables that they set count as well.
    /// </summary>
    internal static bool SomebodyCanAnswer(bool inputRedirected, bool errorRedirected, Func<string, string?> variable)
        => !inputRedirected && !errorRedirected
            && new[] { "CI", "TF_BUILD", "GITHUB_ACTIONS" }.All(name => string.IsNullOrEmpty(variable(name)));

    /// <summary>The option every command that writes takes. <see cref="GlobalOptions.GetValues"/> reads it.</summary>
    public static readonly Option<string?> Option = new("--confirm-env")
    {
        Description = "Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production"
    };

    /// <summary>
    /// Returns once the target may be written to, for the rest of this command. Call it right after the services are
    /// built and before any of them is asked for: nothing has signed in then. Only an environment without a saved type
    /// that is not confirmed is connected to first, to read its type. A preview does not need it. The output format
    /// makes no difference (#1707): the question is on standard error.
    /// </summary>
    /// <param name="services">The services of the connection that will write.</param>
    /// <param name="operation">The operation as errors name it, for example <c>solutions.import</c>.</param>
    /// <param name="options">The options of the command, with the confirmed address.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">The environment is protected and was not confirmed, or another one was.</exception>
    public static Task EnsureAsync(
        IServiceProvider services, string operation, GlobalOptionValues options, CancellationToken cancellationToken)
        => EnsureAsync(services, operation, options.ConfirmEnvironment, cancellationToken);

    /// <inheritdoc cref="EnsureAsync(IServiceProvider, string, GlobalOptionValues, CancellationToken)"/>
    /// <param name="confirmed">The confirmed address, or null.</param>
    public static async Task EnsureAsync(
        IServiceProvider services, string operation, string? confirmed, CancellationToken cancellationToken)
    {
        var confirmation = services.GetRequiredService<IEnvironmentConfirmationService>();
        try
        {
            await confirmation.EnsureConfirmedAsync(operation, confirmed, cancellationToken);
            return;
        }
        catch (PpdsException ex) when (ex.ErrorCode == EnvironmentConfirmationErrorCodes.Required && CanAsk())
        {
            // Asked below.
        }

        var target = await confirmation.GetProtectionAsync(cancellationToken);
        Console.Error.WriteLine($"WARNING: This writes to {target.EnvironmentUrl} {target.Describe()}.{target.MissingTypeNote}");
        Console.Error.Write("Type the environment URL to go on, or press Enter to cancel: ");
        var answer = Console.ReadLine()?.Trim();
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(answer))
            throw new PpdsException(EnvironmentConfirmationErrorCodes.Required, "Cancelled. Nothing was written.");

        await confirmation.EnsureConfirmedAsync(operation, answer, cancellationToken);
    }

    /// <summary>What a preview says about its environment, so that a person can judge where the change would go.</summary>
    public static async Task<PreviewedEnvironment> DescribeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var target = await services.GetRequiredService<IEnvironmentConfirmationService>().GetProtectionAsync(cancellationToken);
        return new PreviewedEnvironment(
            target.EnvironmentUrl, target.Type.ToString(), target.Protection.ToString(), target.NeedsConfirmation);
    }
}

/// <summary>The environment of a preview.</summary>
/// <param name="Url">The address the command resolved.</param>
/// <param name="Type">The saved type, or else the one Dataverse reports; Unknown when neither is known.</param>
/// <param name="Protection">The protection that follows from it.</param>
/// <param name="NeedsConfirmation">Whether the run that writes needs the address confirmed.</param>
internal sealed record PreviewedEnvironment(string Url, string Type, string Protection, bool NeedsConfirmation)
{
    /// <summary>Writes the environment, and what the run that writes will need, to standard error.</summary>
    /// <param name="hasReviewCode">Whether the preview gives a review code, which confirms the environment as well.</param>
    public void Write(bool hasReviewCode = false)
    {
        Console.Error.WriteLine($"Environment: {Url} (type: {Type}, protection: {Protection})");
        if (NeedsConfirmation)
        {
            Console.Error.WriteLine(hasReviewCode
                ? $"It is protected. --reviewed with the code below confirms it. Without --reviewed, add --confirm-env {Url}"
                : $"It is protected. To write to it, add --confirm-env {Url}");
        }
    }
}
