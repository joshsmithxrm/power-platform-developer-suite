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
    /// Refuses an import whose numbers the target would round (#2330). Dataverse rounds a decimal, floating point or currency
    /// value with more decimal places than the target keeps and reports success, so the import would store another number
    /// and not say so.
    /// </summary>
    internal static class DecimalPlacesGuard
    {
        internal const string Reason = "NumberWouldBeRounded";

        private const string CurrencyTable = "transactioncurrency";
        private const int Shown = 10;

        /// <summary>
        /// Checks every number of the data that the import would write. The target is read only when a number has decimals.
        /// A record that a record filter would leave out later is checked too, and a number that a caller's own transformer
        /// sets is not: both may depend on earlier writes.
        /// </summary>
        /// <exception cref="ImportRefusedException">The target would round a number. Nothing was written.</exception>
        internal static async Task EnsureKeptAsync(
            ImportContext context, ISchemaValidator validator, IDataverseConnectionPool pool, CancellationToken cancellationToken)
        {
            var (data, options) = (context.Data, context.Options);
            var numbers = new List<(string Table, string Column, Entity Record, object Value)>();
            foreach (var name in context.Plan.Tiers.SelectMany(tier => tier.Entities))
            {
                if (!data.EntityData.TryGetValue(name, out var records) || ModeOf(data, options, name) is not { } mode)
                {
                    continue;
                }

                var fields = context.TargetFieldMetadata.GetFieldsForEntity(name);
                foreach (var record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var (column, value) in record.Attributes)
                    {
                        if (HasDecimals(value) && validator.ShouldIncludeField(column, mode, fields, out _))
                        {
                            numbers.Add((name, column, record, value));
                        }
                    }
                }
            }

            if (numbers.Count == 0)
            {
                return;
            }

            var columns = new Dictionary<(string, string), AttributeMetadata>();
            foreach (var table in numbers.Select(n => n.Table).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var column in await ReadColumnsAsync(pool, table, cancellationToken).ConfigureAwait(false))
                {
                    columns[Key(table, column.LogicalName)] = column;
                }
            }

            // Dataverse itself refuses a number for a column of another type.
            numbers.RemoveAll(n => !columns.TryGetValue(Key(n.Table, n.Column), out var column) || !IsFor(n.Value, column));
            var places = numbers.Any(n => CurrencyPlaces.AreNeededFor(columns[Key(n.Table, n.Column)]))
                ? WithImportedCurrencies(await CurrencyPlaces.ReadAsync(pool, cancellationToken).ConfigureAwait(false), data, options)
                : null;

            var importedCurrencies = ModeOf(data, options, CurrencyTable) != null && data.EntityData.TryGetValue(CurrencyTable, out var own)
                ? own.Select(c => c.Id).ToHashSet() : [];
            var problems = new List<string>();
            var uncertain = false;
            var advice = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (table, name, record, number) in numbers)
            {
                var column = columns[Key(table, name)];
                var (currency, unknown) = column is MoneyAttributeMetadata { PrecisionSource: 2 }
                    ? CurrencyWrittenWith(record, table, context, validator, places!, importedCurrencies) : default;
                var kept = column switch
                {
                    DecimalAttributeMetadata d => d.Precision,
                    DoubleAttributeMetadata d => d.Precision,
                    _ => CurrencyPlaces.KeptBy((MoneyAttributeMetadata)column, places, currency)
                } ?? 0;
                if (Fits(number, kept))
                {
                    continue;
                }

                problems.Add($"  {table}.{name}, record {record.Id}: the target keeps {kept.ToString(CultureInfo.InvariantCulture)} decimal place(s)" +
                    (unknown is { } why ? $" in the currency with the fewest, which counts because {why.Reason}" : "") + ".");
                if (unknown?.Advice is { } hint)
                {
                    advice.Add(hint);
                }

                uncertain |= unknown != null;
            }

            if (problems.Count > 0)
            {
                throw new ImportRefusedException(Reason,
                    $"The target would {(uncertain ? "or might " : "")}round {problems.Count} number(s) in this data and store another value. Nothing was imported." +
                    Environment.NewLine + string.Join(Environment.NewLine, problems.Take(Shown)) + Environment.NewLine +
                    (problems.Count > Shown ? $"  and {problems.Count - Shown} more." + Environment.NewLine : "") +
                    string.Join(" ", advice.Prepend("Round these numbers in the source, or raise the precision in the target.")));
            }
        }

        /// <summary>
        /// The currency that Dataverse uses when it writes the record's amounts, or why it is not known. An amount written
        /// without a currency takes the one the record has, or the default one, and setting the currency later is too late.
        /// </summary>
        private static (Guid? Currency, (string Reason, string? Advice)? Unknown) CurrencyWrittenWith(
            Entity record, string table, ImportContext context, ISchemaValidator validator, CurrencyPlaces places,
            HashSet<Guid> importedCurrencies)
        {
            const string column = CurrencyPlaces.RecordCurrencyColumn;
            if (!record.Attributes.TryGetValue(column, out var value) || value is not EntityReference currency)
            {
                return (null, ("the data does not contain the record's currency",
                    $"Where the data does not contain the currency, include {column} in the export."));
            }

            if (ModeOf(context.Data, context.Options, table) is { } mode &&
                !validator.ShouldIncludeField(column, mode, context.TargetFieldMetadata.GetFieldsForEntity(table), out _))
            {
                return (null, ("the import cannot set the record's currency", null));
            }

            if (context.Plan.DeferredFields.TryGetValue(table, out var deferred) &&
                deferred.Contains(column, StringComparer.OrdinalIgnoreCase) && context.Lookups!.Defers(table, column, currency))
            {
                return (null, ("this import sets the record's currency only after it has written the amount",
                    $"Where the currency is set after the amount, import the {CurrencyTable} records on their own first, then the rest without them."));
            }

            // A lookup to a record whose own write failed is then left out, and the amount is written without it.
            if (context.Options.SkipUnresolvedLookups && importedCurrencies.Contains(currency.Id))
            {
                return (null, ("this import leaves the record's currency out if it cannot write that currency",
                    $"Where the currency may be left out, import the {CurrencyTable} records on their own first, then the rest without them."));
            }

            return places.ByCurrency.ContainsKey(currency.Id)
                ? (currency.Id, null)
                : (null, ("the target does not have the record's currency",
                    $"Where the target does not have the currency, include the {CurrencyTable} records in the data. If the target has the same currency under another ID, use that ID in the data."));
        }

        private static ImportMode? ModeOf(MigrationData data, ImportOptions options, string table)
        {
            var mode = data.Schema.Entities.FirstOrDefault(e => e.LogicalName.Equals(table, StringComparison.OrdinalIgnoreCase))?.ImportMode
                ?? options.Mode;
            return mode == ImportMode.Skip ? null : mode;
        }

        private static (string, string) Key(string table, string column) => (table.ToLowerInvariant(), column.ToLowerInvariant());

        private static bool HasDecimals(object? value) => value switch
        {
            Money money => money.Value != decimal.Truncate(money.Value),
            decimal number => number != decimal.Truncate(number),
            double number => number != Math.Truncate(number),
            _ => false
        };

        private static bool IsFor(object value, AttributeMetadata column) => value switch
        {
            Money => column is MoneyAttributeMetadata,
            decimal => column is DecimalAttributeMetadata,
            _ => column is DoubleAttributeMetadata
        };

        private static bool Fits(object value, int places) => value switch
        {
            Money money => decimal.Round(money.Value, places) == money.Value,
            decimal number => decimal.Round(number, places) == number,
            _ => Fits((double)value, places)
        };

        /// <summary>
        /// Most decimal numbers have no exact double. Dataverse returns the double nearest to the rounded number, so that one
        /// fits, and so does one next to it, which is the same number after another program's arithmetic.
        /// </summary>
        internal static bool Fits(double value, int places)
        {
            var rounded = double.Parse(value.ToString("F" + places.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
            return value == rounded || value == Math.BitIncrement(rounded) || value == Math.BitDecrement(rounded);
        }

        private static async Task<IEnumerable<AttributeMetadata>> ReadColumnsAsync(
            IDataverseConnectionPool pool, string table, CancellationToken cancellationToken)
        {
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = (RetrieveEntityResponse)await client.ExecuteAsync(
                new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.Attributes }, cancellationToken).ConfigureAwait(false);
            return response.EntityMetadata.Attributes ?? [];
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
