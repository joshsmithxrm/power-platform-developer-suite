using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// An import is refused before its first write when the target would round a number (#2330). Dataverse was seen to store
/// 31.25 as 31 for a currency with 0 places, 1.23456 as 1.235 in a decimal column and 12.123456789 as 12.12346 in a floating
/// point column, and to report success.
/// </summary>
[Trait("Category", "Unit")]
public class DecimalPlacesTests
{
    private static readonly Guid Dollar = new("11111111-1111-1111-1111-111111111111"); // 2 places
    private static readonly Guid Yen = new("22222222-2222-2222-2222-222222222222"); // 0 places
    private static readonly Guid Dinar = new("33333333-3333-3333-3333-333333333333"); // 3 places, not in the target

    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IBulkOperationExecutor> _bulk = new();
    private readonly List<Entity> _written = [];
    private int? _organizationPlaces = 2;

    public DecimalPlacesTests()
    {
        _pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        _pool.AnswerTableTypes();
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) => Metadata(((RetrieveEntityRequest)r).LogicalName));
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => new EntityCollection(((QueryExpression)q).EntityName == "organization"
                ? [new Entity("organization", Guid.NewGuid()) { ["pricingdecimalprecision"] = _organizationPlaces }]
                : [Currency(Dollar, 2), Currency(Yen, 0)]));

        BulkOperationResult Write(string _, IEnumerable<Entity> records)
        {
            var sent = records.ToList();
            lock (_written) _written.AddRange(sent);
            return new BulkOperationResult { SuccessCount = sent.Count, Errors = [] };
        }

        _bulk.Setup(x => x.UpsertMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Write(e, r));
        _bulk.Setup(x => x.UpdateMultipleAsync(It.IsAny<string>(), It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions>(), It.IsAny<DataverseClientOptions>(), It.IsAny<IProgress<ProgressSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string e, IEnumerable<Entity> r, BulkOperationOptions _, DataverseClientOptions _, IProgress<ProgressSnapshot> _, CancellationToken _) => Write(e, r));
    }

    [Theory]
    [InlineData("own", "10.555", null, true)] // the column's own precision: 3
    [InlineData("own", "10.5555", null, false)]
    [InlineData("org", "10.50", null, true)] // the organization's: 2
    [InlineData("org", "10.505", null, false)]
    [InlineData("cur", "31.25", "dollar", true)] // the record's currency
    [InlineData("cur", "31.2500000000", "dollar", true)] // zeros at the end, as Dataverse returns amounts
    [InlineData("cur", "31.255", "dollar", false)]
    [InlineData("cur", "31.25", "yen", false)]
    [InlineData("cur", "-31.25", "yen", false)]
    [InlineData("cur", "31.00", "yen", true)]
    [InlineData("cur", "31.25", null, false)] // unknown: the fewest places of any currency
    [InlineData("readonly", "31.255", "yen", true)] // not written, as a *_base column
    public async Task Amount_IsImportedUnchangedOrTheWholeImportIsRefused(string column, string amount, string? currency, bool imported)
    {
        var record = Order((column, amount, currency switch { "dollar" => Dollar, "yen" => Yen, _ => null }));

        if (imported)
        {
            await ImportAsync(Data(("order", null, [record])));
            Assert.Single(_written);
            return;
        }

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(Data(("order", null, [Order(("own", "1.5", null)), record]))));
        Assert.Equal("NumberWouldBeRounded", refusal.Reason);
        Assert.Contains($"order.{column}, record {record.Id}", refusal.Message);
        Assert.Contains("Nothing was imported", refusal.Message);
        Assert.DoesNotContain(amount, refusal.Message);
        Assert.Equal(column == "cur" && currency == null, refusal.Message.Contains("include transactioncurrencyid in the export"));
        Assert.Equal(column == "cur" && currency == null, refusal.Message.Contains("would or might round"));
        Assert.Empty(_written);
    }

    public static TheoryData<string, object, bool> Numbers => new()
    {
        { "rate", 1.235m, true }, // 3 places
        { "rate", 1.2350000000m, true }, // as Dataverse returns decimals
        { "rate", 1.23456m, false },
        { "rate", 1.2355m, false },
        { "ratio", 12.12346, true }, // 5 places
        { "ratio", -12.12346, true },
        { "ratio", 12.123456789, false },
        { "ratio", 12.123455, false },
        { "ratio", 0.1 + 0.2, true }, // 0.30000000000000004, the double next to 0.3
        { "ratio", 0.300000000001, false },
        { "ratio", 98765432109.87654, true },
        { "ratio", 1e-9, false },
        { "ratio", 1e22, true },
        { "fixedrate", 1.23456m, true } // not written
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public async Task DecimalAndFloatingPoint_FollowTheColumnsOwnPlaces(string column, object value, bool imported)
    {
        // Their places are in the column, so no currency is read.
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No right to read this table."));
        var record = new Entity("order", Guid.NewGuid()) { [column] = value };

        if (imported)
        {
            await ImportAsync(Data(("order", null, [record])));
            Assert.Single(_written);
            return;
        }

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(Data(("order", null, [record]))));
        Assert.Contains($"order.{column}, record {record.Id}: the target keeps {(column == "rate" ? 3 : 5)} decimal place(s).", refusal.Message);
        Assert.Contains("would round 1 number(s)", refusal.Message);
        Assert.Empty(_written);
    }

    /// <summary>Dataverse returned the double nearest to the rounded number for each of 240 random coordinates.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    public void EveryFloatingPointValueThatDataverseReturns_Fits(int places)
    {
        var random = new Random(2330);
        for (var i = 0; i < 20_000; i++)
        {
            var sent = (random.NextDouble() * 2 - 1) * Math.Pow(10, random.Next(0, 12));
            var returned = double.Parse(sent.ToString("F" + places, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(DecimalPlacesGuard.Fits(returned, places), returned.ToString("R"));
        }
    }

    [Fact]
    public async Task OrganizationThatDoesNotSayItsPlaces_KeepsNoneForCertain()
    {
        _organizationPlaces = null;

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(Data(("order", null, [Order(("org", "10.5", null))]))));

        Assert.Contains("the target keeps 0 decimal place(s)", refusal.Message);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task WholeAmounts_ReadNoCurrencies()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No right to read this table."));

        await ImportAsync(Data(("order", null, [Order(("cur", "31.00", null))])));

        Assert.Single(_written);
    }

    [Fact]
    public async Task CurrenciesThatCannotBeRead_StopTheImportBeforeTheFirstWrite()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No right to read this table."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(Data(("order", null, [Order(("cur", "31.25", Dollar))]))));

        Assert.Empty(_written);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(ImportMode.Update, false)]
    [InlineData(ImportMode.Skip, true)]
    public async Task TableMode_DecidesWhetherTheAmountsAreChecked(ImportMode? mode, bool accepted)
    {
        var import = () => ImportAsync(Data(("order", mode, [Order(("cur", "31.25", Yen))])));

        if (accepted) await import();
        else await Assert.ThrowsAsync<ImportRefusedException>(import);

        Assert.Empty(_written);
    }

    [Theory]
    [InlineData(3, "31.255", true)] // imported with the data
    [InlineData(3, "31.2555", false)]
    [InlineData(null, "31.255", false)] // in neither: the fewest places of any
    public async Task CurrencyThatTheImportBringsAlong_CountsWithItsOwnPlaces(int? places, string amount, bool imported)
    {
        var data = Data(("transactioncurrency", null, places is { } p ? [Currency(Dinar, p)] : []), ("order", null, [Order(("cur", amount, Dinar))]));

        if (imported) await ImportAsync(data);
        else await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(data));

        Assert.Equal(imported ? 2 : 0, _written.Count);
    }

    [Fact]
    public async Task CurrencyInBoth_KeepsTheFewerPlaces()
    {
        // The import may not change the target's currency, or only after the amount is written.
        var data = Data(("transactioncurrency", null, [Currency(Yen, 2)]), ("order", null, [Order(("cur", "31.25", Yen))]));

        await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(data));
    }

    [Theory]
    [InlineData("31.25", false)] // fits the record's currency, but the write that carries it does not have that currency
    [InlineData("31.00", true)]
    public async Task CurrencySetAfterTheAmount_CountsAsUnknown(string amount, bool imported)
    {
        var record = Order(("cur", amount, Dollar));
        var data = Data(("order", null, [record]), ("transactioncurrency", null, [Currency(Dollar, 2)]));
        var held = new Dictionary<string, IReadOnlyList<string>> { ["order"] = ["transactioncurrencyid"] };

        if (imported)
        {
            await ImportAsync(data, held);
            // This is what makes the currency unknown: the first write of the record does not carry it.
            Assert.DoesNotContain("transactioncurrencyid", _written.First(e => e.Id == record.Id).Attributes.Keys);
            return;
        }

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(data, held));
        Assert.Contains("only after it has written the amount", refusal.Message);
        Assert.DoesNotContain("in the export", refusal.Message);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task CurrencyColumnThatOnlySometimesWaits_IsKnownWhereItDoesNot()
    {
        // The currency is written before the record, so its value is in the first write although the plan lists the column.
        var record = Order(("cur", "31.25", Dollar));
        var data = Data(("transactioncurrency", null, [Currency(Dollar, 2)]), ("order", null, [record]));

        await ImportAsync(data, new Dictionary<string, IReadOnlyList<string>> { ["order"] = ["transactioncurrencyid"] });

        Assert.Equal(Dollar, _written.First(e => e.Id == record.Id).GetAttributeValue<EntityReference>("transactioncurrencyid").Id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CurrencyThatMayBeLeftOut_CountsAsUnknown(bool skipUnresolved, bool imported)
    {
        var data = Data(("transactioncurrency", null, [Currency(Dollar, 2)]), ("order", null, [Order(("cur", "31.25", Dollar))]));

        if (imported)
        {
            await ImportAsync(data, skipUnresolved: skipUnresolved);
            return;
        }

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(data, skipUnresolved: skipUnresolved));
        Assert.Contains("leaves the record's currency out", refusal.Message);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task CurrencyTheTargetDoesNotHave_IsNamedAsTheReason()
    {
        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(Data(("order", null, [Order(("cur", "31.25", Dinar))]))));

        Assert.Contains("the target does not have the record's currency", refusal.Message);
        Assert.Contains("under another ID, use that ID", refusal.Message);
        Assert.DoesNotContain("in the export", refusal.Message);
    }

    [Fact]
    public async Task ManyAmounts_AreCountedAndTheFirstTenNamed()
    {
        var records = Enumerable.Range(0, 12).Select(_ => Order(("cur", "31.25", Yen))).ToList();

        var refusal = await Assert.ThrowsAsync<ImportRefusedException>(() => ImportAsync(Data(("order", null, records))));

        Assert.Contains("would round 12 number(s)", refusal.Message);
        Assert.Equal(10, records.Count(r => refusal.Message.Contains(r.Id.ToString())));
        Assert.Contains("and 2 more", refusal.Message);
    }

    private Task<ImportResult> ImportAsync(
        MigrationData data, Dictionary<string, IReadOnlyList<string>>? deferred = null, bool skipUnresolved = false)
    {
        var prober = new BulkOperationProber(_bulk.Object);
        var importer = new TieredImporter(_pool.Object, _bulk.Object, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), new SchemaValidator(_pool.Object),
            new DeferredFieldProcessor(_pool.Object, prober), new RelationshipProcessor(_pool.Object), prober);
        return importer.ImportAsync(data, new ExecutionPlan
        {
            Tiers = data.Schema.Entities.Select((e, i) => new ImportTier { TierNumber = i, Entities = [e.LogicalName] }).ToList(),
            DeferredFields = deferred ?? []
        }, new ImportOptions { Mode = ImportMode.Upsert, SkipUnresolvedLookups = skipUnresolved });
    }

    private static MigrationData Data(params (string Table, ImportMode? Mode, List<Entity> Records)[] tables) => new()
    {
        Schema = new MigrationSchema
        {
            Entities = tables.Select(t => new EntitySchema { LogicalName = t.Table, DisplayName = t.Table, PrimaryIdField = t.Table + "id", ImportMode = t.Mode }).ToList()
        },
        EntityData = tables.ToDictionary(t => t.Table, t => (IReadOnlyList<Entity>)t.Records)
    };

    private static Entity Order((string Column, string Amount, Guid? Currency) value)
    {
        var order = new Entity("order", Guid.NewGuid())
        {
            [value.Column] = new Money(decimal.Parse(value.Amount, System.Globalization.CultureInfo.InvariantCulture))
        };
        if (value.Currency is { } currency) order["transactioncurrencyid"] = new EntityReference("transactioncurrency", currency);
        return order;
    }

    private static Entity Currency(Guid id, int places) => new("transactioncurrency", id) { ["currencyprecision"] = places };

    private static RetrieveEntityResponse Metadata(string table)
    {
        AttributeMetadata[] columns = table == "order"
            ?
            [
                Money("own", 0, 3), Money("org", 1, 4), Money("cur", 2, 4), Money("readonly", 2, 4, writable: false),
                Writable(new DecimalAttributeMetadata { LogicalName = "rate", Precision = 3 }),
                Writable(new DecimalAttributeMetadata { LogicalName = "fixedrate", Precision = 3 }, false),
                Writable(new DoubleAttributeMetadata { LogicalName = "ratio", Precision = 5 }),
                Writable(new LookupAttributeMetadata { LogicalName = "transactioncurrencyid" })
            ]
            : [Writable(new IntegerAttributeMetadata { LogicalName = "currencyprecision" })];
        var metadata = new EntityMetadata { LogicalName = table };
        Set(metadata, nameof(metadata.Attributes), columns);
        return new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = metadata } };
    }

    private static MoneyAttributeMetadata Money(string name, int source, int precision, bool writable = true)
        => Writable(new MoneyAttributeMetadata { LogicalName = name, PrecisionSource = source, Precision = precision }, writable);

    private static T Writable<T>(T column, bool writable = true) where T : AttributeMetadata
    {
        Set(column, nameof(column.IsValidForCreate), writable);
        Set(column, nameof(column.IsValidForUpdate), writable);
        return column;
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
