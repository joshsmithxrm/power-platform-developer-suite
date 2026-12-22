using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Models;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Refuses an import whose amounts the target would round (#2330). Dataverse rounds an amount with more decimal places
    /// than the target keeps and reports success, so the import would store another amount and not say so.
    /// </summary>
    internal static class AmountPlacesGuard
    {
        internal const string Reason = "AmountWouldBeRounded";

        private const string CurrencyTable = "transactioncurrency";
        private const int Shown = 10;

        /// <summary>
        /// Checks every amount the import would write. The target is read only when an amount has decimals.
        /// A record that a record filter would leave out later is checked too: a filter may depend on earlier writes.
        /// </summary>
        /// <exception cref="ImportRefusedException">The target would round an amount. Nothing was written.</exception>
        internal static async Task EnsureKeptAsync(
            MigrationData data, ExecutionPlan plan, ImportOptions options, FieldMetadataCollection metadata,
            ISchemaValidator validator, IDataverseConnectionPool pool, CancellationToken cancellationToken)
        {
            var amounts = new List<(string Table, string Column, Entity Record, decimal Value)>();
            foreach (var name in plan.Tiers.SelectMany(tier => tier.Entities))
            {
                if (!data.EntityData.TryGetValue(name, out var records) || ModeOf(data, options, name) is not { } mode)
                {
                    continue;
                }

                var fields = metadata.GetFieldsForEntity(name);
                foreach (var record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var (column, value) in record.Attributes)
                    {
                        if (value is Money { Value: var amount } && amount != decimal.Truncate(amount) &&
                            validator.ShouldIncludeField(column, mode, fields, out _))
                        {
                            amounts.Add((name, column, record, amount));
                        }
                    }
                }
            }

            if (amounts.Count == 0)
            {
                return;
            }

            var columns = new Dictionary<(string, string), MoneyAttributeMetadata>();
            foreach (var table in amounts.Select(a => a.Table).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var column in await ReadMoneyColumnsAsync(pool, table, cancellationToken).ConfigureAwait(false))
                {
                    columns[Key(table, column.LogicalName)] = column;
                }
            }

            // A target column of another type refuses the amount itself.
            amounts.RemoveAll(a => !columns.ContainsKey(Key(a.Table, a.Column)));
            var places = amounts.Any(a => CurrencyPlaces.AreNeededFor(columns[Key(a.Table, a.Column)]))
                ? WithImportedCurrencies(await CurrencyPlaces.ReadAsync(pool, cancellationToken).ConfigureAwait(false), data, options)
                : null;

            var problems = new List<string>();
            foreach (var (table, name, record, amount) in amounts)
            {
                var column = columns[Key(table, name)];
                var currency = record.Attributes.TryGetValue(CurrencyPlaces.RecordCurrencyColumn, out var given)
                    ? (given as EntityReference)?.Id : null;
                var kept = CurrencyPlaces.KeptBy(column, places, currency) ?? 0;
                if (decimal.Round(amount, kept) == amount)
                {
                    continue;
                }

                var unknownCurrency = column.PrecisionSource == 2 && (currency is not { } id || !places!.ByCurrency.ContainsKey(id));
                problems.Add($"  {table}.{name}, record {record.Id}: the target keeps {kept.ToString(CultureInfo.InvariantCulture)} decimal place(s)" +
                    (unknownCurrency ? " in the currency with the fewest, and the record's currency is not known" : "") + ".");
            }

            if (problems.Count > 0)
            {
                throw new ImportRefusedException(Reason,
                    $"The target would round {problems.Count} amount(s) in this data and store another value. Nothing was imported." +
                    Environment.NewLine + string.Join(Environment.NewLine, problems.Take(Shown)) + Environment.NewLine +
                    (problems.Count > Shown ? $"  and {problems.Count - Shown} more." + Environment.NewLine : "") +
                    "Round these amounts in the source, or raise the precision in the target." +
                    (problems.Any(p => p.Contains("is not known", StringComparison.Ordinal))
                        ? $" Where the currency is not known, include {CurrencyPlaces.RecordCurrencyColumn} in the export." : ""));
            }
        }

        private static ImportMode? ModeOf(MigrationData data, ImportOptions options, string table)
        {
            var mode = data.Schema.Entities.FirstOrDefault(e => e.LogicalName.Equals(table, StringComparison.OrdinalIgnoreCase))?.ImportMode
                ?? options.Mode;
            return mode == ImportMode.Skip ? null : mode;
        }

        private static (string, string) Key(string table, string column) => (table.ToLowerInvariant(), column.ToLowerInvariant());

        private static async Task<IEnumerable<MoneyAttributeMetadata>> ReadMoneyColumnsAsync(
            IDataverseConnectionPool pool, string table, CancellationToken cancellationToken)
        {
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = (RetrieveEntityResponse)await client.ExecuteAsync(
                new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.Attributes }, cancellationToken).ConfigureAwait(false);
            return response.EntityMetadata.Attributes?.OfType<MoneyAttributeMetadata>() ?? [];
        }

        /// <summary>
        /// Adds the currencies the import itself writes. For one the target has too, the fewer places count, because the
        /// import may not change it.
        /// </summary>
        private static CurrencyPlaces WithImportedCurrencies(CurrencyPlaces target, MigrationData data, ImportOptions options)
        {
            if (!data.EntityData.TryGetValue(CurrencyTable, out var records) || ModeOf(data, options, CurrencyTable) == null)
            {
                return target;
            }

            var byCurrency = new Dictionary<Guid, int>(target.ByCurrency);
            foreach (var record in records)
            {
                if (record.Attributes.TryGetValue("currencyprecision", out var value) && value is int imported)
                {
                    byCurrency[record.Id] = byCurrency.TryGetValue(record.Id, out var own) ? Math.Min(own, imported) : imported;
                }
            }

            return target with { ByCurrency = byCurrency };
        }
    }
}
