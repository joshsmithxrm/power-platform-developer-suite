using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;

namespace PPDS.Dataverse.Metadata
{
    /// <summary>
    /// The decimal places of currency columns whose own metadata does not hold them, because they come from the organization's
    /// pricing precision or from the record's currency. Dataverse rounds an amount with more places and reports success.
    /// </summary>
    /// <param name="Organization">The organization's pricing precision, or null when the organization does not say.</param>
    /// <param name="ByCurrency">The precision of each currency of the organization, also of inactive ones, which records may still have.</param>
    internal sealed record CurrencyPlaces(int? Organization, IReadOnlyDictionary<Guid, int> ByCurrency)
    {
        /// <summary>The column that holds a record's currency, in every table with currency columns.</summary>
        public const string RecordCurrencyColumn = "transactioncurrencyid";

        /// <summary>The most places any currency column keeps, whatever its precision says.</summary>
        public const int Most = 4;

        /// <summary>The fewest places of any currency: what a record keeps for certain when its currency is not known.</summary>
        public int? Fewest => ByCurrency.Count == 0 ? null : ByCurrency.Values.Min();

        /// <summary>
        /// How many places <paramref name="column"/> keeps for certain, or null when that is not known.
        /// </summary>
        /// <param name="column">The currency column.</param>
        /// <param name="places">The places read from the environment, or null when they were not read.</param>
        /// <param name="recordCurrency">
        /// The record's currency. When it is null or not a currency of the environment, the fewest places of any currency count.
        /// </param>
        public static int? KeptBy(MoneyAttributeMetadata? column, CurrencyPlaces? places, Guid? recordCurrency)
        {
            // PrecisionSource 0: the column's own Precision governs; 1: the organization's pricing precision; 2: the
            // precision of the record's currency.
            int? kept = column?.PrecisionSource switch
            {
                0 => column.Precision ?? Most,
                1 => places?.Organization,
                2 => recordCurrency is { } id && places != null && places.ByCurrency.TryGetValue(id, out var own) ? own : places?.Fewest,
                _ => null
            };
            return kept is { } known ? Math.Min(known, Most) : null;
        }

        /// <summary>Whether the places of <paramref name="column"/> are not in its own metadata and have to be read.</summary>
        public static bool AreNeededFor(AttributeMetadata? column) => column is MoneyAttributeMetadata { PrecisionSource: 1 or 2 };

        /// <summary>Reads the organization's pricing precision and the precision of every currency.</summary>
        public static async Task<CurrencyPlaces> ReadAsync(IDataverseConnectionPool pool, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(pool);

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
    }
}
