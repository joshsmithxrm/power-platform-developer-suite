using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Formats;

/// <summary>
/// #1943: every value in a data archive is read by one fixed format per column type, whatever the machine's
/// culture, and a value in another form refuses the archive with a coded error that names the table, the column and
/// the record's position. Each test runs under several cultures and must give the same result under each.
/// </summary>
[Trait("Category", "Unit")]
public class CmtDataReaderValueFormatTests
{
    // en-US and de-DE differ in the decimal separator; sv-SE writes a negative number with U+2212, not '-'.
    public static readonly TheoryData<string> Cultures = new() { "en-US", "de-DE", "sv-SE" };

    private const string RecordId1 = "11111111-1111-1111-1111-111111111111";
    private const string RecordId2 = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public void Cultures_UnderTest_HaveTheirOwnNumberFormats()
    {
        // Guards against a runtime in globalization-invariant mode, where every culture would format like the
        // invariant one and these tests would prove nothing.
        CultureInfo.GetCultureInfo("de-DE").NumberFormat.NumberDecimalSeparator.Should().Be(",");
        CultureInfo.GetCultureInfo("sv-SE").NumberFormat.NegativeSign.Should().Be("−");
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task DecimalValue_WithComma_RefusesTheArchive_NamingTableColumnAndPosition(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            // The first record is valid, so the refused one is record 2.
            var stream = CreateArchive("decimal",
                Record(RecordId1, "1.5"),
                Record(RecordId2, "1,5"));

            var act = async () => await NewReader().ReadAsync(stream);

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.ErrorCode.Should().Be("Validation.ArchiveValueInvalid");
            ex.EntityName.Should().Be("test");
            ex.FieldName.Should().Be("testfield");
            ex.ColumnType.Should().Be("decimal");
            ex.RecordPosition.Should().Be(2);
            ex.Message.Should().Contain("table 'test'").And.Contain("record 2").And.Contain("column 'testfield'")
                .And.Contain("'1,5'").And.Contain("No record from the archive was written");
            ex.Message.Should().NotContain(RecordId2).And.NotContain(RecordId1);
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task MoneyValue_WithComma_RefusesTheArchive(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var act = async () => await NewReader().ReadAsync(CreateArchive("money", Record(RecordId1, "1,5")));

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.RecordPosition.Should().Be(1);
            ex.ColumnType.Should().Be("money");
        });
    }

    public static IEnumerable<object[]> RefusedValues()
    {
        var cases = new (string Type, string Value)[]
        {
            // Whole numbers, choices, states and statuses: an optional sign and digits only.
            ("integer", "1,000"), ("integer", "1.000"), ("integer", "1.5"), ("integer", " 42"), ("integer", "42 "),
            ("integer", "−+5"), ("integer", "−"), ("integer", "2147483648"), ("integer", "1e3"), ("integer", "0x10"), ("integer", "٤٢"),
            ("int", "12abc"), ("number", "(5)"),
            ("bigint", "9223372036854775808"), ("bigint", "1,000"),
            ("picklist", "100,000,000"), ("optionsetvalue", "1.0"), ("state", "one"), ("status", " 1"),
            // Choices: whole numbers in brackets between two -1. PPDS 1.x wrote the class name instead (#2117).
            ("optionsetvaluecollection", "Microsoft.Xrm.Sdk.OptionSetValueCollection"), ("optionsetvaluecollection", "[-1]"),
            ("optionsetvaluecollection", "[-1,1]"), ("optionsetvaluecollection", "[1,2]"), ("optionsetvaluecollection", "[-1,1, 2,-1]"),
            ("optionsetvaluecollection", "[-1,x,-1]"), ("optionsetvaluecollection", "[-1,2147483648,-1]"),
            ("optionsetvaluecollection", "[-1,,-1]"), ("optionsetvaluecollection", "1,2"),
            ("virtual", "Microsoft.Xrm.Sdk.OptionSetValueCollection"), ("virtual", "System.Byte[]"),
            ("partylist", "Microsoft.Xrm.Sdk.EntityCollection"), ("managedproperty", "Microsoft.Xrm.Sdk.BooleanManagedProperty"),
            ("calendarrules", "Microsoft.Xrm.Sdk.EntityCollection"),
            // Decimal and money: no group separators, exponent, currency, parentheses, trailing sign or bare point.
            ("decimal", "1,5"), ("decimal", "1,234.5"), ("decimal", "1.234,5"), ("decimal", "1e3"), ("decimal", "(5)"),
            ("decimal", "5-"), ("decimal", ".5"), ("decimal", "5."), ("decimal", " 1.5"), ("decimal", "¤1.5"),
            ("decimal", "1 000"), ("decimal", "NaN"), ("decimal", "−1.5"), ("float", "−1.5"), ("money", "$100.00"), ("money", "100,00"),
            ("decimal", "99999999999999999999999999999"),
            // A successful decimal.TryParse can silently drop nonzero digits to fit the decimal scale or range.
            ("decimal", "0.00000000000000000000000000001"), ("money", "-0.00000000000000000000000000001"),
            ("decimal", "1.00000000000000000000000000005"), ("money", "1.00000000000000000000000000005"),
            ("decimal", "79228162514264337593543950335.1"), ("money", "-79228162514264337593543950335.1"),
            ("money", "1234567890123456789012345678.94"),
            // Floating point: as decimal, with an optional exponent, finite.
            ("float", "1,5"), ("float", "NaN"), ("float", "Infinity"), ("float", "∞"), ("float", "1e400"),
            ("float", "1.5e"), ("double", "1,234.5"), ("float", "1e-400"), ("float", "-0.5e-400"),
            // Yes/no: True, False, 1, 0.
            ("boolean", "yes"), ("boolean", "2"), ("boolean", "no"), ("boolean", " True"), ("bool", "-1"),
            // Date and time: ISO 8601 with seconds and a zone.
            ("datetime", "2026-01-15"), ("datetime", "2026-01-15T09:30:00"), ("datetime", "01/15/2026 09:30:00"),
            ("datetime", "15.01.2026 09:30:00"), ("datetime", "2026-01-15 09:30:00Z"), ("datetime", "2026-01-15T09:30Z"),
            ("datetime", "2026-13-15T09:30:00Z"), ("datetime", "2026-01-15T09:30:00.12345678Z"), ("datetime", "15 January 2026"),
            // Ids: 8-4-4-4-12 hexadecimal digits, optionally braced.
            ("guid", "not-an-id"), ("guid", "33333333333333333333333333333333"), ("uniqueidentifier", "+3333333-3333-3333-3333-333333333333"),
        };

        foreach (var culture in new[] { "en-US", "de-DE", "sv-SE" })
        {
            foreach (var (type, value) in cases)
            {
                yield return new object[] { culture, type, value };
            }
        }
    }

    [Theory]
    [MemberData(nameof(RefusedValues))]
    public async Task ValueNotInItsTypesFormat_RefusesTheArchive(string culture, string type, string value)
    {
        await UnderCulture(culture, async () =>
        {
            var act = async () => await NewReader().ReadAsync(CreateArchive(type, Record(RecordId1, value)));

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.EntityName.Should().Be("test");
            ex.FieldName.Should().Be("testfield");
            ex.RecordPosition.Should().Be(1);
            ex.Message.Should().NotContain(RecordId1);
        });
    }

    public static IEnumerable<object[]> AcceptedValues()
    {
        var cases = new (string Type, string Value, object Expected)[]
        {
            ("integer", "42", 42), ("integer", "-42", -42), ("integer", "+42", 42), ("integer", "0", 0),
            ("int", "2147483647", int.MaxValue), ("number", "-2147483648", int.MinValue),
            ("bigint", "-9223372036854775808", long.MinValue),
            // A leading U+2212 minus sign, as PPDS wrote whole numbers before #1943 under Swedish, Norwegian or Finnish.
            ("integer", "−5", -5), ("bigint", "−9000000000", -9000000000L),
            ("decimal", "1.5", 1.5m), ("decimal", "-1234.5678", -1234.5678m), ("decimal", "100", 100m), ("money", "100.0000", new Money(100.0000m)),
            ("decimal", "1.50000000000000000000000000000", 1.5m),
            ("money", "-0001.50000000000000000000000000000", new Money(-1.5m)),
            ("decimal", "0.0000000000000000000000000001", 0.0000000000000000000000000001m),
            ("money", "+79228162514264337593543950335.00", new Money(decimal.MaxValue)),
            ("float", "1.5", 1.5d), ("float", "-1234.5", -1234.5d), ("float", "1E-05", 1E-05d), ("float", "1.5E+20", 1.5E+20d),
            ("double", "2.5e3", 2500d), ("float", "0.0", 0d), ("float", "0e-400", 0d),
            ("boolean", "True", true), ("boolean", "False", false), ("boolean", "true", true), ("bool", "1", true), ("bool", "0", false),
        };

        foreach (var culture in new[] { "en-US", "de-DE", "sv-SE" })
        {
            foreach (var (type, value, expected) in cases)
            {
                yield return new object[] { culture, type, value, expected };
            }
        }
    }

    [Theory]
    [MemberData(nameof(AcceptedValues))]
    public async Task ValueInItsTypesFormat_IsReadTheSameUnderEveryCulture(string culture, string type, string value, object expected)
    {
        await UnderCulture(culture, async () =>
        {
            var result = await NewReader().ReadAsync(CreateArchive(type, Record(RecordId1, value)));

            var actual = result.EntityData["test"].Single()["testfield"];
            actual.Should().BeOfType(expected.GetType());
            actual.Should().Be(expected);
        });
    }

    [Theory]
    [InlineData("optionsetvaluecollection", "[-1,100000000,100000001,-1]", new[] { 100000000, 100000001 })]
    [InlineData("optionsetvaluecollection", "[-1,-5,7,-1]", new[] { -5, 7 })]
    [InlineData("optionsetvaluecollection", "[-1,-1]", new int[0])]
    [InlineData("virtual", "[-1,100000000,-1]", new[] { 100000000 })]
    public async Task Choices_AreReadAsACollection(string type, string value, int[] expected)
    {
        var result = await NewReader().ReadAsync(CreateArchive(type, Record(RecordId1, value)));

        result.EntityData["test"].Single()["testfield"].Should().BeOfType<OptionSetValueCollection>()
            .Which.Select(c => c.Value).Should().Equal(expected);
    }

    [Fact]
    public async Task ClassNameInAnOldArchive_IsRefused_AndSaysToExportAgain()
    {
        var act = async () => await NewReader().ReadAsync(
            CreateArchive("virtual", Record(RecordId1, "Microsoft.Xrm.Sdk.OptionSetValueCollection")));

        (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which.Message.Should()
            .Contain("table 'test'").And.Contain("column 'testfield'").And.Contain("export the data again");
    }

    [Fact]
    public async Task TextThatLooksLikeAClassName_StaysText()
    {
        var result = await NewReader().ReadAsync(CreateArchive("string", Record(RecordId1, "System.Byte[]")));

        result.EntityData["test"].Single()["testfield"].Should().Be("System.Byte[]");
    }

    [Fact]
    public async Task ActivityPartiesWrittenAsElements_AreRefused_NotDropped()
    {
        var act = async () => await NewReader().ReadAsync(CreateArchive("partylist",
            $@"<record id=""{RecordId1}""><field name=""testfield"" value=""""><activitypointerrecords id=""{RecordId2}"" /></field></record>"));

        (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which.Message.Should().Contain("activity parties");
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task ChoiceStateAndStatus_AreReadInvariantly(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            foreach (var type in new[] { "picklist", "optionsetvalue", "optionset", "state", "status" })
            {
                foreach (var value in new[] { "-100000001", "−100000001" })
                {
                    var result = await NewReader().ReadAsync(CreateArchive(type, Record(RecordId1, value)));
                    result.EntityData["test"].Single()["testfield"].Should().BeOfType<OptionSetValue>()
                        .Which.Value.Should().Be(-100000001);
                }
            }
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task DateTime_IsReadAsTheSameUtcInstant_WithItsZone(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var expected = new DateTime(2026, 1, 15, 9, 30, 0, DateTimeKind.Utc).AddTicks(1234567);

            foreach (var value in new[]
                     {
                         "2026-01-15T09:30:00.1234567Z",
                         "2026-01-15T10:30:00.1234567+01:00",
                         "2026-01-15T04:30:00.1234567-05:00",
                     })
            {
                var result = await NewReader().ReadAsync(CreateArchive("datetime", Record(RecordId1, value)));
                var actual = (DateTime)result.EntityData["test"].Single()["testfield"];
                actual.Kind.Should().Be(DateTimeKind.Utc);
                actual.Should().Be(expected);
            }

            var noFraction = await NewReader().ReadAsync(CreateArchive("datetime", Record(RecordId1, "2026-01-15T00:00:00Z")));
            ((DateTime)noFraction.EntityData["test"].Single()["testfield"]).Should()
                .Be(new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc));
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task Guid_IsReadInBothSpellings(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var id = new Guid("33333333-aaaa-4bbb-8ccc-dddddddddddd");
            foreach (var value in new[] { "33333333-aaaa-4bbb-8ccc-dddddddddddd", "{33333333-AAAA-4BBB-8CCC-DDDDDDDDDDDD}" })
            {
                var result = await NewReader().ReadAsync(CreateArchive("guid", Record(RecordId1, value)));
                result.EntityData["test"].Single()["testfield"].Should().Be(id);
            }
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task StringColumn_KeepsTheTextAsWritten(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var result = await NewReader().ReadAsync(CreateArchive("string", Record(RecordId1, "1,5")));
            result.EntityData["test"].Single()["testfield"].Should().Be("1,5");
        });
    }

    [Fact]
    public async Task LongValue_IsCutInTheMessage()
    {
        var value = new string('9', 30) + "," + new string('9', 100);

        var act = async () => await NewReader().ReadAsync(CreateArchive("decimal", Record(RecordId1, value)));

        var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
        ex.Message.Should().NotContain(value).And.Contain("131 characters");
    }

    [Fact]
    public async Task GuidValue_IsNotRepeatedInTheMessage()
    {
        const string damaged = "+3333333-3333-3333-3333-333333333333";

        var act = async () => await NewReader().ReadAsync(CreateArchive("guid", Record(RecordId1, damaged)));

        var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
        ex.Message.Should().NotContain("3333333-3333");
        Regex.IsMatch(ex.Message, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}").Should().BeFalse();
    }

    // ---------------------------------------------------------------------------------------------
    // Ids outside id columns: lookups, record ids and many-to-many ids (#1943, review M2). Each was dropped
    // without a word before; each now refuses the archive without repeating the id.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task InferredLookup_WithoutSchemaField_RefusesMalformedIdWithoutEchoingIt()
    {
        const string id = "33333333333333333333333333333333";
        using var stream = CreateRawArchive(
            @"<entities><entity name=""test"" displayname=""Test""><fields /></entity></entities>",
            $@"<entities><entity name=""test""><records><record id=""{RecordId1}""><field name=""parentid"" lookupentity=""account"">{id}</field></record></records></entity></entities>");

        var act = async () => await NewReader().ReadAsync(stream);

        var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
        ex.Message.Should().NotContain(id).And.NotContain(RecordId1).And.Contain("8-4-4-4-12").And.Contain("lookupentity");
        ex.ColumnType.Should().Be("lookup");
        ex.FieldName.Should().Be("parentid");
    }

    public static IEnumerable<object[]> RefusedLookups()
    {
        var badIds = new[] { "zzz", "33333333333333333333333333333333", "(33333333-3333-3333-3333-333333333333)", " 33333333-3333-3333-3333-333333333333" };
        foreach (var culture in new[] { "en-US", "de-DE", "sv-SE" })
        {
            foreach (var type in new[] { "entityreference", "lookup", "customer", "owner" })
            {
                foreach (var id in badIds)
                {
                    yield return new object[] { culture, type, id, true };
                }

                // A readable id without lookupentity names no table.
                yield return new object[] { culture, type, "33333333-3333-3333-3333-333333333333", false };
            }
        }
    }

    [Theory]
    [MemberData(nameof(RefusedLookups))]
    public async Task Lookup_WithAnUnreadableIdOrNoTable_RefusesTheArchive(string culture, string type, string id, bool withTable)
    {
        await UnderCulture(culture, async () =>
        {
            var table = withTable ? @" lookupentity=""account""" : string.Empty;
            var records =
                $@"<record id=""{RecordId1}""><field name=""testfield"" value=""33333333-3333-3333-3333-333333333333"" lookupentity=""account"" /></record>" +
                $@"<record id=""{RecordId2}""><field name=""testfield"" value=""{SecurityElement.Escape(id)}""{table} /></record>";
            var stream = CreateRawArchive(
                $@"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""{type}"" displayname=""Test Field"" /></fields></entity></entities>",
                $@"<entities><entity name=""test""><records>{records}</records></entity></entities>");

            var act = async () => await NewReader().ReadAsync(stream);

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.EntityName.Should().Be("test");
            ex.FieldName.Should().Be("testfield");
            ex.RecordPosition.Should().Be(2);
            ex.Message.Should().NotContain("33333333").And.NotContain(RecordId2).And.Contain("lookupentity");
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task Lookup_InElementContent_IsStillRead(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var stream = CreateRawArchive(
                @"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""entityreference"" displayname=""Test Field"" /></fields></entity></entities>",
                $@"<entities><entity name=""test""><records><record id=""{RecordId1}""><field name=""testfield"" lookupentity=""account"">{{33333333-3333-3333-3333-333333333333}}</field></record></records></entity></entities>");

            var result = await NewReader().ReadAsync(stream);

            ((EntityReference)result.EntityData["test"].Single()["testfield"]).Id.Should().Be(new Guid("33333333-3333-3333-3333-333333333333"));
        });
    }

    [Theory]
    [InlineData("en-US", @"id=""zz""")]
    [InlineData("de-DE", @"id=""33333333333333333333333333333333""")]
    [InlineData("sv-SE", @"id=""""")]
    [InlineData("en-US", "")]
    public async Task Record_WithAMissingOrUnreadableId_RefusesTheArchive(string culture, string idAttribute)
    {
        await UnderCulture(culture, async () =>
        {
            var records =
                Record(RecordId1, "1.5") +
                $@"<record {idAttribute}><field name=""testfield"" value=""2.5"" /></record>";
            var stream = CreateArchive("decimal", records);

            var act = async () => await NewReader().ReadAsync(stream);

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.EntityName.Should().Be("test");
            ex.FieldName.Should().Be("id");
            ex.ColumnType.Should().Be("id");
            ex.RecordPosition.Should().Be(2);
            ex.Message.Should().Contain("record 2").And.Contain("the record's id").And.NotContain("33333333");
        });
    }

    public static IEnumerable<object[]> RefusedManyToMany()
    {
        const string good = "44444444-4444-4444-4444-444444444444";
        foreach (var culture in new[] { "en-US", "de-DE", "sv-SE" })
        {
            yield return new object[] { culture, @"sourceid=""zz""", $"<targetid>{good}</targetid>", "the sourceid" };
            yield return new object[] { culture, string.Empty, $"<targetid>{good}</targetid>", "the sourceid" };
            yield return new object[] { culture, $@"sourceid=""{RecordId1}""", $"<targetid>{good}</targetid><targetid>44444444444444444444444444444444</targetid>", "target id 2" };
            yield return new object[] { culture, $@"sourceid=""{RecordId1}""", "<targetid>not-an-id</targetid>", "target id 1" };
        }
    }

    [Theory]
    [MemberData(nameof(RefusedManyToMany))]
    public async Task ManyToMany_WithAnUnreadableId_RefusesTheArchive(string culture, string sourceAttribute, string targets, string what)
    {
        await UnderCulture(culture, async () =>
        {
            var m2m =
                $@"<m2mrelationship sourceid=""{RecordId1}"" targetentityname=""role"" targetentitynameidfield=""roleid"" m2mrelationshipname=""test_roles""><targetids><targetid>44444444-4444-4444-4444-444444444444</targetid></targetids></m2mrelationship>" +
                $@"<m2mrelationship {sourceAttribute} targetentityname=""role"" targetentitynameidfield=""roleid"" m2mrelationshipname=""test_roles""><targetids>{targets}</targetids></m2mrelationship>";
            var stream = CreateRawArchive(
                @"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""string"" displayname=""Test Field"" /></fields></entity></entities>",
                $@"<entities><entity name=""test""><records>{Record(RecordId1, "x")}</records><m2mrelationships>{m2m}</m2mrelationships></entity></entities>");

            var act = async () => await NewReader().ReadAsync(stream);

            var ex = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
            ex.EntityName.Should().Be("test");
            ex.FieldName.Should().Be("test_roles");
            ex.RecordPosition.Should().Be(2);
            ex.Message.Should().Contain("many-to-many relationship 'test_roles', entry 2").And.Contain(what)
                .And.NotContain("4444").And.NotContain(RecordId1);
        });
    }

    [Theory]
    [InlineData("decimal", "1,5")]
    [InlineData("money", "0.00000000000000000000000000001")]
    [InlineData("decimal", "79228162514264337593543950335.1")]
    public async Task Import_OfAnArchiveWithARefusedValue_SendsNothingToDataverse(string columnType, string invalidValue)
    {
        // Both import and copy use this path: TieredImporter.ImportAsync(path) reads the
        // whole archive first, so a refused value stops it before any connection is taken or request is built.
        var pool = new Moq.Mock<PPDS.Dataverse.Pooling.IDataverseConnectionPool>(Moq.MockBehavior.Strict);
        var bulk = new Moq.Mock<PPDS.Dataverse.BulkOperations.IBulkOperationExecutor>(Moq.MockBehavior.Strict);
        var prober = new PPDS.Migration.Import.BulkOperationProber(bulk.Object);
        var importer = new PPDS.Migration.Import.TieredImporter(
            pool.Object,
            bulk.Object,
            NewReader(),
            new Moq.Mock<PPDS.Migration.Analysis.IDependencyGraphBuilder>(Moq.MockBehavior.Strict).Object,
            new Moq.Mock<PPDS.Migration.Analysis.IExecutionPlanBuilder>(Moq.MockBehavior.Strict).Object,
            new Moq.Mock<PPDS.Migration.Import.ISchemaValidator>(Moq.MockBehavior.Strict).Object,
            new PPDS.Migration.Import.DeferredFieldProcessor(pool.Object, prober),
            new PPDS.Migration.Import.RelationshipProcessor(pool.Object),
            prober,
            migrationOptions: null,
            pluginStepManager: new Moq.Mock<PPDS.Migration.Import.IPluginStepManager>(Moq.MockBehavior.Strict).Object,
            logger: null);

        var path = Path.Combine(Path.GetTempPath(), $"ppds-1943-{Guid.NewGuid():N}.zip");
        try
        {
            using (var archive = CreateArchive(columnType, Record(RecordId1, "1.5"), Record(RecordId2, invalidValue)))
            {
                await File.WriteAllBytesAsync(path, archive.ToArray());
            }

            var act = async () => await importer.ImportAsync(path);

            (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which.RecordPosition.Should().Be(2);
            pool.VerifyNoOtherCalls();
            bulk.VerifyNoOtherCalls();
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Round trip: what the exporter (CmtDataWriter) writes for each column type is read back as the same value,
    // also when the archive is written under one culture and read under another.
    // ---------------------------------------------------------------------------------------------

    public static readonly TheoryData<string, string> CulturePairs = new()
    {
        { "en-US", "en-US" },
        { "de-DE", "de-DE" },
        { "sv-SE", "sv-SE" },
        { "de-DE", "en-US" },
        { "en-US", "de-DE" },
        { "sv-SE", "en-US" },
    };

    [Theory]
    [MemberData(nameof(CulturePairs))]
    public async Task EveryColumnType_RoundTripsThroughTheExporterFormat(string writeCulture, string readCulture)
    {
        var accountId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var uniqueId = Guid.NewGuid();

        // Values as Dataverse returns them for each column type; date and time values come back in UTC.
        var source = new Entity("account", accountId)
        {
            ["accountid"] = accountId,
            ["name"] = "Contoso 1,5",
            ["numberofemployees"] = -5,
            ["new_count"] = 1234567,
            ["new_bignumber"] = -9000000000L,
            ["new_rate"] = -1234.5678m,
            ["revenue"] = new Money(1234.50m),
            ["new_ratio"] = 1E-05d,
            ["new_large"] = -1.5E+20d,
            ["new_plain"] = 1234.5d,
            ["modifiedon"] = new DateTime(2026, 1, 15, 9, 30, 0, DateTimeKind.Utc).AddTicks(1234567), // user local
            ["new_dateonly"] = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc), // date only
            ["new_independent"] = new DateTime(2026, 1, 15, 18, 45, 10, DateTimeKind.Utc), // time zone independent
            ["donotemail"] = true,
            ["donotphone"] = false,
            ["industrycode"] = new OptionSetValue(100000001),
            ["new_negativechoice"] = new OptionSetValue(-1),
            ["statecode"] = new OptionSetValue(1),
            ["statuscode"] = new OptionSetValue(2),
            ["parentaccountid"] = new EntityReference("account", parentId) { Name = "Parent 1,5" },
            ["ownerid"] = new EntityReference("systemuser", ownerId),
            ["new_uniqueid"] = uniqueId,
        };

        // Column types as the schema generator names them.
        var fields = new List<FieldSchema>
        {
            Field("accountid", "guid"), Field("name", "string"), Field("numberofemployees", "integer"),
            Field("new_count", "integer"), Field("new_bignumber", "bigint"), Field("new_rate", "decimal"),
            Field("revenue", "money"), Field("new_ratio", "float"), Field("new_large", "float"), Field("new_plain", "float"),
            Field("modifiedon", "datetime"), Field("new_dateonly", "datetime"), Field("new_independent", "datetime"),
            Field("donotemail", "boolean"), Field("donotphone", "boolean"), Field("industrycode", "picklist"),
            Field("new_negativechoice", "picklist"), Field("statecode", "state"), Field("statuscode", "status"),
            Field("parentaccountid", "entityreference"), Field("ownerid", "owner"), Field("new_uniqueid", "guid"),
        };

        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new() { LogicalName = "account", DisplayName = "Account", PrimaryIdField = "accountid", PrimaryNameField = "name", Fields = fields },
                },
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new List<Entity> { source } },
        };

        var stream = new MemoryStream();
        await UnderCulture(writeCulture, () => new CmtDataWriter().WriteAsync(data, stream));
        stream.Position = 0;

        MigrationData read = null!;
        await UnderCulture(readCulture, async () => read = await NewReader().ReadAsync(stream));

        var record = read.EntityData["account"].Single();
        record.Id.Should().Be(accountId);
        record["accountid"].Should().Be(accountId);
        record["name"].Should().Be("Contoso 1,5");
        record["numberofemployees"].Should().Be(-5);
        record["new_count"].Should().Be(1234567);
        record["new_bignumber"].Should().Be(-9000000000L);
        record["new_rate"].Should().Be(-1234.5678m);
        record["revenue"].Should().Be(new Money(1234.50m), "the SDK value for a money column is Money");
        record["new_ratio"].Should().Be(1E-05d);
        record["new_large"].Should().Be(-1.5E+20d);
        record["new_plain"].Should().Be(1234.5d);
        foreach (var name in new[] { "modifiedon", "new_dateonly", "new_independent" })
        {
            var value = (DateTime)record[name];
            value.Kind.Should().Be(DateTimeKind.Utc);
            value.Should().Be((DateTime)source[name]);
        }

        record["donotemail"].Should().Be(true);
        record["donotphone"].Should().Be(false);
        ((OptionSetValue)record["industrycode"]).Value.Should().Be(100000001);
        ((OptionSetValue)record["new_negativechoice"]).Value.Should().Be(-1);
        ((OptionSetValue)record["statecode"]).Value.Should().Be(1);
        ((OptionSetValue)record["statuscode"]).Value.Should().Be(2);
        var parent = (EntityReference)record["parentaccountid"];
        parent.LogicalName.Should().Be("account");
        parent.Id.Should().Be(parentId);
        parent.Name.Should().Be("Parent 1,5");
        var owner = (EntityReference)record["ownerid"];
        owner.LogicalName.Should().Be("systemuser");
        owner.Id.Should().Be(ownerId);
        record["new_uniqueid"].Should().Be(uniqueId);
        record.Attributes.Should().HaveCount(source.Attributes.Count);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task Exporter_WritesNegativeWholeNumbersWithAnAsciiMinus(string culture)
    {
        var entity = new Entity("account", Guid.NewGuid())
        {
            ["numberofemployees"] = -5,
            ["new_bignumber"] = -9000000000L,
            ["new_negativechoice"] = new OptionSetValue(-1),
        };
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new()
                    {
                        LogicalName = "account", DisplayName = "Account", PrimaryIdField = "accountid", PrimaryNameField = "name",
                        Fields = new List<FieldSchema> { Field("numberofemployees", "integer"), Field("new_bignumber", "bigint"), Field("new_negativechoice", "picklist") },
                    },
                },
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["account"] = new List<Entity> { entity } },
        };

        var stream = new MemoryStream();
        await UnderCulture(culture, () => new CmtDataWriter().WriteAsync(data, stream));
        stream.Position = 0;

        string dataXml;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        using (var reader = new StreamReader(archive.GetEntry("data.xml")!.Open()))
        {
            dataXml = await reader.ReadToEndAsync();
        }

        dataXml.Should().Contain(@"value=""-5""").And.Contain(@"value=""-9000000000""").And.Contain(@"value=""-1""");
        dataXml.Should().NotContain("−");
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task ConfigurationMigrationToolArchive_IsRead(string culture)
    {
        // Column types and value spellings as Microsoft's Configuration Migration Tool writes them: CMT type names,
        // money with four decimals, yes/no as True/False, dates in UTC with seven fraction digits, lookups as
        // value + lookupentity.
        const string schemaXml = @"<entities><entity name=""account"" displayname=""Account"" etc=""1"" primaryidfield=""accountid"" primarynamefield=""name""><fields>
            <field displayname=""Account"" name=""accountid"" type=""guid"" primaryKey=""true"" />
            <field displayname=""Name"" name=""name"" type=""string"" />
            <field displayname=""Employees"" name=""numberofemployees"" type=""number"" />
            <field displayname=""Revenue"" name=""revenue"" type=""money"" />
            <field displayname=""Rate"" name=""new_rate"" type=""decimal"" />
            <field displayname=""Ratio"" name=""new_ratio"" type=""float"" />
            <field displayname=""Do not email"" name=""donotemail"" type=""bool"" />
            <field displayname=""Created"" name=""overriddencreatedon"" type=""datetime"" />
            <field displayname=""Industry"" name=""industrycode"" type=""optionsetvalue"" />
            <field displayname=""Status"" name=""statecode"" type=""state"" />
            <field displayname=""Status reason"" name=""statuscode"" type=""status"" />
            <field displayname=""Parent"" name=""parentaccountid"" type=""entityreference"" lookupType=""account"" />
            </fields></entity></entities>";
        const string dataXml = @"<entities timestamp=""2026-01-23T10:30:00.0000000Z""><entity name=""account"" displayname=""Account""><records>
            <record id=""11111111-1111-1111-1111-111111111111"">
              <field name=""accountid"" value=""11111111-1111-1111-1111-111111111111"" />
              <field name=""name"" value=""Contoso"" />
              <field name=""numberofemployees"" value=""250"" />
              <field name=""revenue"" value=""1500000.0000"" />
              <field name=""new_rate"" value=""0.0750000000"" />
              <field name=""new_ratio"" value=""0.25"" />
              <field name=""donotemail"" value=""True"" />
              <field name=""overriddencreatedon"" value=""2019-03-27T19:39:17.0000000Z"" />
              <field name=""industrycode"" value=""100000003"" />
              <field name=""statecode"" value=""0"" />
              <field name=""statuscode"" value=""1"" />
              <field name=""parentaccountid"" value=""22222222-2222-2222-2222-222222222222"" lookupentity=""account"" lookupentityname=""Parent"" />
            </record></records><m2mrelationships /></entity></entities>";

        await UnderCulture(culture, async () =>
        {
            var result = await NewReader().ReadAsync(CreateRawArchive(schemaXml, dataXml));

            var record = result.EntityData["account"].Single();
            record["numberofemployees"].Should().Be(250);
            record["revenue"].Should().Be(new Money(1500000m));
            record["new_rate"].Should().Be(0.075m);
            record["new_ratio"].Should().Be(0.25d);
            record["donotemail"].Should().Be(true);
            record["overriddencreatedon"].Should().Be(new DateTime(2019, 3, 27, 19, 39, 17, DateTimeKind.Utc));
            ((OptionSetValue)record["industrycode"]).Value.Should().Be(100000003);
            ((OptionSetValue)record["statecode"]).Value.Should().Be(0);
            ((OptionSetValue)record["statuscode"]).Value.Should().Be(1);
            ((EntityReference)record["parentaccountid"]).Id.Should().Be(new Guid("22222222-2222-2222-2222-222222222222"));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // Schema attributes: read independently of the machine's culture.
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task SchemaTimestampAndNumbers_AreReadInvariantly(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            var schema = await ReadSchema(@"<entities timestamp=""2026-01-23T10:30:00Z""><entity name=""test"" displayname=""Test"" etc=""10001"">
                <fields><field name=""f"" displayname=""F"" type=""string"" maxlength=""100"" /></fields></entity></entities>");

            schema.GeneratedAt.Should().Be(new DateTime(2026, 1, 23, 10, 30, 0, DateTimeKind.Utc));
            schema.GeneratedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
            schema.Entities[0].ObjectTypeCode.Should().Be(10001);
            schema.Entities[0].Fields[0].MaxLength.Should().Be(100);
        });
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task SchemaTimestamp_InACultureSpecificForm_IsNotUsed(string culture)
    {
        await UnderCulture(culture, async () =>
        {
            // Read as 4 March under en-US and 3 April under de-DE before; now not read under either.
            var schema = await ReadSchema(@"<entities timestamp=""03/04/2026 10:30:00""><entity name=""test"" displayname=""Test""><fields /></entity></entities>");

            schema.GeneratedAt.Should().BeNull();
        });
    }

    // ---- #2281: a field's own type, a blank table name and a trailing line break ----

    [Fact]
    public async Task FieldWithItsOwnType_IsStillReadInTheSchemaTypesFormat()
    {
        static string WithType(string value) =>
            $@"<record id=""{RecordId1}""><field name=""testfield"" type=""string"" value=""{value}"" /></record>";

        var read = await NewReader().ReadAsync(CreateArchive("decimal", WithType("1.5")));
        var act = async () => await NewReader().ReadAsync(CreateArchive("decimal", WithType("1,5")));

        read.EntityData["test"].Single()["testfield"].Should().Be(1.5m);
        (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which.ColumnType.Should().Be("decimal");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("new_unknown")]
    public async Task FieldWithItsOwnType_DecidesWhenTheSchemaTypeHasNoFixedFormat(string schemaType)
    {
        var record = $@"<record id=""{RecordId1}""><field name=""testfield"" type=""integer"" value=""42"" /></record>";

        var read = await NewReader().ReadAsync(CreateArchive(schemaType, record));

        read.EntityData["test"].Single()["testfield"].Should().Be(42);
    }

    [Theory]
    [InlineData("integer", @"lookupentity=""account""")]
    [InlineData("integer", @"type=""lookup""")]
    [InlineData("entityreference", @"type=""string"" lookupentity=""account""")]
    public async Task ValueMarkedAsALookup_IsNeverRepeatedInTheError(string schemaType, string marks)
    {
        // An id without hyphens is recognized only by the marks on its field.
        var record = $@"<record id=""{RecordId1}""><field name=""testfield"" {marks} value=""55555555555555555555555555555555"" /></record>";

        var act = async () => await NewReader().ReadAsync(CreateArchive(schemaType, record));

        var error = (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which;
        error.ColumnType.Should().Be(schemaType);
        error.Message.Should().NotContain("5555");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("&#10;")]
    public async Task Lookup_WithABlankTable_RefusesTheArchive(string table)
    {
        var record = $@"<record id=""{RecordId1}""><field name=""testfield"" lookupentity=""{table}"" value=""{RecordId2}"" /></record>";

        var act = async () => await NewReader().ReadAsync(CreateArchive("entityreference", record));

        await act.Should().ThrowAsync<ArchiveValueFormatException>();
    }

    [Theory]
    [InlineData("record")]
    [InlineData("guid")]
    [InlineData("lookup")]
    public async Task IdWithATrailingLineBreak_RefusesTheArchive(string where)
    {
        var id = "66666666-6666-6666-6666-666666666666&#10;";
        var record = where switch
        {
            "record" => $@"<record id=""{id}""><field name=""testfield"" value=""{RecordId2}"" /></record>",
            "guid" => $@"<record id=""{RecordId1}""><field name=""testfield"" value=""{id}"" /></record>",
            _ => $@"<record id=""{RecordId1}""><field name=""testfield"" lookupentity=""account"" value=""{id}"" /></record>"
        };

        var act = async () => await NewReader().ReadAsync(CreateArchive(where == "lookup" ? "lookup" : "guid", record));

        (await act.Should().ThrowAsync<ArchiveValueFormatException>()).Which.Message.Should().NotContain("6666");
    }

    // ---------------------------------------------------------------------------------------------

    private static FieldSchema Field(string name, string type) => new() { LogicalName = name, DisplayName = name, Type = type };

    private static CmtDataReader NewReader() => new(new CmtSchemaReader());

    private static async Task<MigrationSchema> ReadSchema(string xml)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        return await new CmtSchemaReader().ReadAsync(stream);
    }

    private static async Task UnderCulture(string culture, Func<Task> action)
    {
        var priorCulture = CultureInfo.CurrentCulture;
        var priorUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = priorCulture;
            CultureInfo.CurrentUICulture = priorUiCulture;
        }
    }

    private static string Record(string id, string value) =>
        $@"<record id=""{id}""><field name=""testfield"" value=""{SecurityElement.Escape(value)}"" /></record>";

    private static MemoryStream CreateArchive(string type, params string[] records) =>
        CreateRawArchive(
            $@"<entities><entity name=""test"" displayname=""Test""><fields><field name=""testfield"" type=""{type}"" displayname=""Test Field"" /></fields></entity></entities>",
            $@"<entities><entity name=""test""><records>{string.Concat(records)}</records></entity></entities>");

    private static MemoryStream CreateRawArchive(string schemaXml, string dataXml)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("data_schema.xml").Open()))
            {
                writer.Write(schemaXml);
            }

            using (var writer = new StreamWriter(archive.CreateEntry("data.xml").Open()))
            {
                writer.Write(dataXml);
            }
        }

        stream.Position = 0;
        return stream;
    }

    [Theory]
    [InlineData(@" timestamp=""2020-01-01T02:00:00.0000000+02:00""", true)]
    [InlineData(@" timestamp=""2020-01-01T00:00:00.0000000Z""", true)]
    [InlineData(@" timestamp=""01/01/2020 00:00:00""", false)]
    [InlineData(@" timestamp=""""", false)]
    [InlineData("", false)]
    public async Task ExportTime_IsReadFromTheArchive_AndUnknownOtherwise(string attribute, bool known)
    {
        var stream = CreateRawArchive(
            @"<entities><entity name=""test"" displayname=""Test""><fields /></entity></entities>",
            $@"<entities{attribute}><entity name=""test""><records /></entity></entities>");

        var result = await NewReader().ReadAsync(stream);

        result.ExportedAt.Should().Be(known ? new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) : default);
    }
}
