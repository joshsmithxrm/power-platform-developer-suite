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
    /// <summary>
    /// Whether standard input is redirected; then nobody can answer, so nothing is asked. Replaceable in tests.
    /// </summary>
    internal static Func<bool> IsInputRedirected { get; set; } = () => Console.IsInputRedirected;

    /// <summary>The option every command that writes takes. <see cref="GlobalOptions.GetValues"/> reads it.</summary>
    public static readonly Option<string?> Option = new("--confirm-env")
    {
        Description = "Confirm writing to this environment, by its full URL. Needed when it is saved as Production or has no saved type"
    };

    /// <summary>
    /// Returns once the target may be written to, for the rest of this command. Call it right after the services are
    /// built and before any of them is asked for: nothing has signed in then. A preview does not need it. The output
    /// format makes no difference (#1707): the question is on standard error.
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
        catch (PpdsException ex) when (ex.ErrorCode == EnvironmentConfirmationErrorCodes.Required && !IsInputRedirected())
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
}
