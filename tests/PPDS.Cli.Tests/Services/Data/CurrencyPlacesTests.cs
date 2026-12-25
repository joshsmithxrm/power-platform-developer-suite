using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.CsvLoader;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using Xunit;
using static PPDS.Cli.Tests.Services.Data.ColumnValueTestSupport;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// Cents in currency columns whose places come from the organization or the record's currency. Dataverse rounds more places
/// and reports success, so a value is sent only when the places read from the environment hold it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1916")]
public sealed class CurrencyPlacesTests : IDisposable
{
    private const string Table = "test_order";
    private const string Dollar = "11111111-1111-1111-1111-111111111111";
    private const string Yen = "22222222-2222-2222-2222-222222222222";
    private const string Dinar = "33333333-3333-3333-3333-333333333333";
    private const string Row1 = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string Row2 = "aaaaaaaa-0000-0000-0000-000000000002";

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-currency-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    // The organization's pricing precision (3 here), whatever the currency.
    [InlineData(1, null, "10.505", "money:10.505")]
    [InlineData(1, Yen, "10.505", "money:10.505")]
    [InlineData(1, null, "10.5055", null)]
    // The currency given with the value.
    [InlineData(2, Dollar, "10.50", "money:10.50")]
    [InlineData(2, Dollar, "10.505", null)]
    [InlineData(2, Dinar, "10.505", "money:10.505")]
    [InlineData(2, Yen, "10", "money:10")]
    [InlineData(2, Yen, "10.00", "money:10.00")]
    [InlineData(2, Yen, "10.5", null)]
    // No currency: the fewest places of any (0 here). One the environment does not have: refused.
    [InlineData(2, null, "10", "money:10")]
    [InlineData(2, null, "10.5", null)]
    [InlineData(2, Row1, "10.5", null)]
    // The column's own precision (2) is not changed by any of this.
    [InlineData(0, Dinar, "10.505", null)]
    [InlineData(0, Yen, "10.50", "money:10.50")]
    // A source PPDS does not know: whole amounts only.
    [InlineData(null, Dollar, "10.5", null)]
    [InlineData(null, Dollar, "10", "money:10")]
    public void Amount_IsAdmittedOnlyWithThePlacesTheColumnKeeps(int? source, string? currency, string text, string? expected)
    {
        var options = new ColumnValueOptions
        {
            CurrencyPlaces = new CurrencyPlaces(3, new Dictionary<Guid, int> { [new(Dollar)] = 2, [new(Yen)] = 0, [new(Dinar)] = 3 }),
            RecordCurrency = currency == null ? null : Guid.Parse(currency)
        };

        foreach (var result in InEveryCulture(() => ColumnValueConverter.Convert(text, Currency("price", 2, source), options)))
        {
            Assert.Equal(expected != null, result.IsAdmitted);
            if (expected != null) Assert.Equal(expected, Describe(result.Value));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnknownPlaces_TakeWholeAmountsOnly(int source)
    {
        var options = new ColumnValueOptions { CurrencyPlaces = new CurrencyPlaces(null, new Dictionary<Guid, int>()) };

        Assert.True(ColumnValueConverter.Convert("10.00", Currency("price", 2, source), options).IsAdmitted);
        Assert.Contains("whole amounts only", ColumnValueConverter.Convert("10.5", Currency("price", 2, source), options).Refusal);
        Assert.False(ColumnValueConverter.Convert("10.55555", Currency("price", 2, source), options).IsAdmitted);
    }

    [Theory]
    [InlineData("10.5", true)] // the dollar would hold it
    [InlineData("10.555", false)] // no currency would
    [InlineData("10,5", false)] // not a number in any
    public void Refusal_AsksForTheCurrencyOnlyWhenThatCouldHelp(string text, bool asks)
    {
        var options = new ColumnValueOptions { CurrencyPlaces = new CurrencyPlaces(2, new Dictionary<Guid, int> { [new(Dollar)] = 2, [new(Yen)] = 0 }) };

        var result = ColumnValueConverter.Convert(text, Currency("price", 2, 2), options);

        Assert.False(result.IsAdmitted);
        Assert.Equal(asks, result.Refusal!.Contains("given in transactioncurrencyid"));
        // Giving it also writes it, so the message must not lead to a record with another currency.
        Assert.Equal(asks, result.Refusal.Contains("also sets the record's currency: for an existing record, give the one it already has"));
    }

    [Fact]
    public async Task CurrencyTheEnvironmentDoesNotHave_IsNotReportedAsNotGiven()
    {
        var service = new DataUpdateValueService(Pool([(Yen, 0), (Dollar, 2)]).Object);

        var refusal = await Assert.ThrowsAsync<DataValuesRefusedException>(
            () => service.ConvertSetValuesAsync(Table, "price=10.5,transactioncurrencyid=" + Dinar));

        var message = Assert.Single(refusal.Problems).Message;
        Assert.Contains("not one of this environment", message);
        Assert.DoesNotContain("not given", message);
    }

    [Fact]
    public async Task WholeAmounts_NeedNeitherTheOrganizationNorItsCurrencies()
    {
        var pool = Pool([(Dollar, 2)]);
        var client = Mock.Get(await pool.Object.GetClientAsync());
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No right to read this table."));
        var service = new DataUpdateValueService(pool.Object);

        var set = await service.ConvertSetValuesAsync(Table, "price=10.00,listprice=7,test_name=1.5");
        var file = await service.ReadUpdateFileAsync(Table, Csv($"test_orderid,price\n{Row1},10.0\n"), null, null);
        var (refusal, sent) = await LoadAsync("test_name,price\nA,10\n", null, pool);

        Assert.Equal("money:10.00", Describe(set["price"]));
        Assert.Equal("money:10.0", Describe(Assert.Single(file)["price"]));
        Assert.Null(refusal);
        Assert.Equal("money:10", Describe(Assert.Single(sent)["price"]));
    }

    [Theory]
    [InlineData("price=10.5,transactioncurrencyid=" + Dollar, true)]
    [InlineData("TransactionCurrencyId=" + Dollar + ",price=10.5", true)]
    [InlineData("price=10.5,transactioncurrencyid=transactioncurrency:" + Dollar, true)]
    [InlineData("price=10.5,transactioncurrencyid=" + Yen, false)]
    [InlineData("price=10.5", false)]
    [InlineData("price=10.5,transactioncurrencyid=null", false)]
    [InlineData("listprice=10.5", true)]
    public async Task Set_UsesTheCurrencyGivenInAnyPosition(string set, bool admitted)
    {
        var service = new DataUpdateValueService(Pool([(Yen, 0), (Dollar, 2)]).Object);

        if (admitted)
            Assert.Contains("money:10.5", (await service.ConvertSetValuesAsync(Table, set)).Values.Select(Describe));
        else
            await Assert.ThrowsAsync<DataValuesRefusedException>(() => service.ConvertSetValuesAsync(Table, set));
    }

    [Fact]
    public async Task UpdateFile_ChecksEachRowAgainstItsOwnCurrency()
    {
        var service = new DataUpdateValueService(Pool([(Yen, 0), (Dollar, 2)]).Object);
        var good = Csv($"test_orderid,price,transactioncurrencyid\n{Row1},10.5,{Dollar}\n{Row2},10,{Yen}\n");
        var bad = Csv($"test_orderid,price,transactioncurrencyid\n{Row1},10.5,{Dollar}\n{Row2},10.5,{Yen}\n");
        var none = Csv($"test_orderid,price,transactioncurrencyid\n{Row1},10.5,\n");

        var records = await service.ReadUpdateFileAsync(Table, good, null, null);

        Assert.Equal(["money:10.5", "money:10"], records.Select(r => Describe(r["price"])));
        foreach (var (file, row) in new[] { (bad, 2), (none, 1) })
        {
            var refusal = await Assert.ThrowsAsync<DataValuesRefusedException>(() => service.ReadUpdateFileAsync(Table, file, null, null));
            var problem = Assert.Single(refusal.Problems);
            Assert.Equal((row, "price"), (problem.Row, problem.Column));
        }
    }

    [Theory]
    [InlineData("test_name,price,transactioncurrencyid\nA,10.5," + Dollar + "\nB,10," + Yen + "\n", null)]
    [InlineData("test_name,price,transactioncurrencyid\nA,10.5," + Dollar + "\nB,10.5," + Yen + "\n", "2:price")]
    [InlineData("test_name,price\nA,10.5\n", "1:price")]
    [InlineData("test_name,listprice\nA,10.5\n", null)]
    [InlineData("test_name,listprice\nA,10.555\n", "1:listprice")]
    public async Task Load_ChecksEachRowAgainstItsOwnCurrency(string csv, string? refusedAt)
    {
        var (refusal, sent) = await LoadAsync(csv, null, Pool([(Yen, 0), (Dollar, 2)]));

        Assert.Equal(refusedAt, refusal == null ? null : string.Join(" ", refusal.Problems.Select(p => $"{p.Row}:{p.Column}")));
        Assert.Equal(refusedAt == null, sent.Count > 0);
    }

    [Fact]
    public async Task Load_UsesACurrencyFoundByItsCode()
    {
        var mapping = CsvMappingFile.Read("""
            { "version": "1.0", "columns": {
              "Price": { "field": "price" },
              "Currency": { "field": "transactioncurrencyid", "lookup": { "entity": "transactioncurrency", "matchBy": "field", "keyField": "isocurrencycode" } } } }
            """);

        var (refusal, sent) = await LoadAsync("Price,Currency\n10.5,C2\n", mapping, Pool([(Yen, 0), (Dollar, 2)]));
        var (refused, _) = await LoadAsync("Price,Currency\n10.5,C0\n", mapping, Pool([(Yen, 0), (Dollar, 2)]));

        Assert.Null(refusal);
        Assert.Equal("money:10.5", Describe(Assert.Single(sent)["price"]));
        Assert.Equal("Price", Assert.Single(refused!.Problems).Column);
    }

    [Fact]
    public async Task EveryCurrencyIsRead_AlsoFromLaterPages()
    {
        // The test pool returns one record per page. The currency with the fewest places is on the last one.
        var service = new DataUpdateValueService(Pool([(Dollar, 2), (Dinar, 3), (Yen, 0)]).Object);

        await Assert.ThrowsAsync<DataValuesRefusedException>(() => service.ConvertSetValuesAsync(Table, "price=10.5"));
    }

    [Fact]
    public async Task PlacesAreReadOnlyWhenAColumnNeedsThem()
    {
        var pool = Pool([(Dollar, 2)]);

        await new DataUpdateValueService(pool.Object).ConvertSetValuesAsync(Table, "ownprice=10.5,test_name=A");
        await LoadAsync("test_name,ownprice\nA,10.5\n", null, pool);

        var client = Mock.Get(await pool.Object.GetClientAsync());
        client.Verify(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PlacesThatCannotBeRead_StopTheCommandBeforeAnythingIsWritten()
    {
        var pool = Pool([(Dollar, 2)]);
        var client = Mock.Get(await pool.Object.GetClientAsync());
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SENTINEL"));

        var update = await Assert.ThrowsAsync<PpdsException>(() => new DataUpdateValueService(pool.Object).ConvertSetValuesAsync(Table, "price=10.5"));
        // The bulk executor is strict and would fail the test with another exception if it were called.
        var load = await Assert.ThrowsAsync<PpdsException>(() => LoadAsync("test_name,price\nA,10.5\n", null, pool));

        foreach (var error in new[] { update, load })
        {
            Assert.Contains("Nothing was written", error.UserMessage);
            Assert.DoesNotContain("SENTINEL", error.UserMessage);
        }
    }

    private static Mock<IDataverseConnectionPool> Pool((string Id, int Places)[] currencies) => PoolWithTables(
        new TestTable(Table, Table + "id",
        [
            Text("test_name"), Currency("ownprice", 2), Currency("listprice", 4, precisionSource: 1), Currency("price", 4, precisionSource: 2),
            Lookup("transactioncurrencyid", "transactioncurrency"),
        ]),
        new TestTable("organization", "organizationid", [])
        {
            Records = [new Entity("organization", Guid.NewGuid()) { ["pricingdecimalprecision"] = 2 }]
        },
        new TestTable("transactioncurrency", "transactioncurrencyid", [Text("isocurrencycode")])
        {
            Records = currencies.Select(c => new Entity("transactioncurrency", Guid.Parse(c.Id))
            {
                ["currencyprecision"] = c.Places, ["isocurrencycode"] = "C" + c.Places
            }).ToList()
        });

    private async Task<(DataValuesRefusedException? Refusal, List<Entity> Sent)> LoadAsync(
        string csv, CsvMappingConfig? mapping, Mock<IDataverseConnectionPool> pool)
    {
        var sent = new List<Entity>();
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        bulk.Setup(b => b.UpsertMultipleAsync(Table, It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                sent.AddRange(entities);
                return new BulkOperationResult { SuccessCount = sent.Count };
            });
        try
        {
            await new CsvDataLoader(pool.Object, bulk.Object).LoadAsync(Csv(csv), new CsvLoadOptions { EntityLogicalName = Table, Mapping = mapping });
            return (null, sent);
        }
        catch (DataValuesRefusedException ex)
        {
            return (ex, sent);
        }
    }

    private string Csv(string content)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        return path;
    }
}
