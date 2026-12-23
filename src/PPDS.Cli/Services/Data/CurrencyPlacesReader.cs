using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Data;

/// <summary>Reads the <see cref="CurrencyPlaces"/> of an environment for the values a command was given.</summary>
internal static class CurrencyPlacesReader
{
    /// <summary>
    /// Reads the places from the environment when an amount in <paramref name="columns"/> needs them, else returns null.
    /// A whole amount fits every currency, so it needs none.
    /// </summary>
    /// <param name="pool">The connection pool.</param>
    /// <param name="columns">Each column with the texts given for it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">The organization or its currencies could not be read; nothing was written.</exception>
    internal static async Task<CurrencyPlaces?> ReadIfNeededAsync(
        IDataverseConnectionPool pool, IEnumerable<(AttributeMetadata? Column, IEnumerable<string> Texts)> columns, CancellationToken cancellationToken)
    {
        if (!columns.Any(c => CurrencyPlaces.AreNeededFor(c.Column) && c.Texts.Any(HasDecimals)))
        {
            return null;
        }

        try
        {
            return await CurrencyPlaces.ReadAsync(pool, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
        {
            var code = ExceptionMapper.CodeOfFailedRead(ex);
            throw new PpdsException(code,
                code == ErrorCodes.Query.ExecutionFailed
                    ? "The decimal places of the organization and its currencies could not be read, so the amounts cannot be checked. Nothing was written."
                    : $"The decimal places of the organization and its currencies could not be read: {ex.Message.TrimEnd('.')}. Nothing was written.",
                ex);
        }
    }

    private static bool HasDecimals(string text)
        => text.IndexOf('.') is >= 0 and var point && text.AsSpan(point + 1).Trim('0').Length > 0;
}
