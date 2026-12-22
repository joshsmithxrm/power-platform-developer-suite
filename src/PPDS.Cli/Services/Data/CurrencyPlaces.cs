using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Data;

/// <summary>
/// The decimal places of currency columns whose own metadata does not hold them, because they come from the organization's
/// pricing precision or from the record's currency. Dataverse rounds a value with more places and reports success, so a
/// value is only sent when these places are known to hold it.
/// </summary>
/// <param name="Organization">The organization's pricing precision, or null when the organization does not say.</param>
/// <param name="ByCurrency">The precision of each currency of the organization, also of inactive ones, which records may still have.</param>
public sealed record CurrencyPlaces(int? Organization, IReadOnlyDictionary<Guid, int> ByCurrency)
{
    /// <summary>The column that holds a record's currency, in every table with currency columns.</summary>
    internal const string RecordCurrencyColumn = "transactioncurrencyid";

    /// <summary>The fewest places of any currency: what a record keeps for certain when its currency is not known.</summary>
    internal int? Fewest => ByCurrency.Count == 0 ? null : ByCurrency.Values.Min();

    private static bool HasDecimals(string text)
        => text.IndexOf('.') is >= 0 and var point && text.AsSpan(point + 1).Trim('0').Length > 0;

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
        if (!columns.Any(c => c.Column is MoneyAttributeMetadata { PrecisionSource: 1 or 2 } && c.Texts.Any(HasDecimals)))
        {
            return null;
        }

        try
        {
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var organization = (await client.RetrieveMultipleAsync(
                new QueryExpression("organization") { ColumnSet = new ColumnSet("pricingdecimalprecision") },
                cancellationToken).ConfigureAwait(false)).Entities.FirstOrDefault();

            var byCurrency = new Dictionary<Guid, int>();
            var query = new QueryExpression("transactioncurrency")
            {
                ColumnSet = new ColumnSet("currencyprecision"),
                PageInfo = new PagingInfo { PageNumber = 1, Count = 5000 }
            };
            query.AddOrder("transactioncurrencyid", OrderType.Ascending);
            while (true)
            {
                var page = await client.RetrieveMultipleAsync(query, cancellationToken).ConfigureAwait(false);
                foreach (var currency in page.Entities)
                {
                    // A currency that does not say how many places it has holds whole amounts for certain.
                    byCurrency[currency.Id] = currency.GetAttributeValue<int?>("currencyprecision") ?? 0;
                }

                if (!page.MoreRecords)
                {
                    break;
                }

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }

            return new CurrencyPlaces(organization?.GetAttributeValue<int?>("pricingdecimalprecision"), byCurrency);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
        {
            throw new PpdsException(ErrorCodes.Query.ExecutionFailed,
                "The decimal places of the organization and its currencies could not be read, so the amounts cannot be checked. Nothing was written.",
                ex);
        }
    }
}
