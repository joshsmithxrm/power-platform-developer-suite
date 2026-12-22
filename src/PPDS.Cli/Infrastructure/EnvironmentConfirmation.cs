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

    /// <summary>The option every such command takes.</summary>
    public static Option<string?> CreateOption() => new("--confirm-env")
    {
        Description = "Confirm writing to this environment, by its full URL. Needed when it is saved as Production or has no saved type"
    };

    /// <summary>
    /// Returns once the target may be written to, for the rest of this command. Call it before the first write, and before
    /// work that is wasted when the answer is no.
    /// </summary>
    /// <param name="services">The services of the connection that will write.</param>
    /// <param name="operation">The operation as errors name it, for example <c>solutions.import</c>.</param>
    /// <param name="confirmed">The value of the option, or null.</param>
    /// <param name="mayAsk">False when the output is for a program, such as JSON.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">The environment is protected and was not confirmed, or another one was.</exception>
    public static async Task EnsureAsync(
        IServiceProvider services, string operation, string? confirmed, bool mayAsk, CancellationToken cancellationToken)
    {
        var confirmation = services.GetRequiredService<IEnvironmentConfirmationService>();
        try
        {
            await confirmation.EnsureConfirmedAsync(operation, confirmed, cancellationToken);
            return;
        }
        catch (PpdsException ex) when (ex.ErrorCode == EnvironmentConfirmationErrorCodes.Required && mayAsk && !IsInputRedirected())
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
