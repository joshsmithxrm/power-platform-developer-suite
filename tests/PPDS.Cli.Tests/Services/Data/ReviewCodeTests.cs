using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Services.Data;
using Xunit;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>Issue 1705: which values the review code of a preview tells apart.</summary>
[Trait("Category", "Unit")]
public sealed class ReviewCodeTests
{
    private static readonly Guid Record = Guid.NewGuid();

    public static TheoryData<object?, object?, bool> Values => new()
    {
        { new Money(100.5m), new Money(100.50m), true },
        { 1.5m, 1.5000000000m, true },
        { null, "", true },
        { 1.5m, 1.51m, false },
        { "a", "a ", false },
        { "1", 1, false },
        { new OptionSetValue(1), new OptionSetValue(2), false },
        { true, false, false },
        { new DateTime(2024, 1, 1, 9, 0, 0, DateTimeKind.Utc), new DateTime(2024, 1, 1, 9, 0, 1, DateTimeKind.Utc), false },
        { new EntityReference("contact", Guid.NewGuid()), new EntityReference("contact", Guid.NewGuid()), false },
        { new byte[] { 1 }, new byte[] { 2 }, false },
        { new OptionSetValueCollection { new(1), new(2) }, new OptionSetValueCollection { new(2), new(1) }, true },
        { new OptionSetValueCollection { new(1), new(2) }, new OptionSetValueCollection { new(1) }, false },
        { Parties("a"), Parties("b"), false },
        { Parties("a"), Parties("a"), true }
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void CurrentAndNewValues_AreToldApart_WhenTheyDiffer(object? one, object? other, bool same)
    {
        Code(newValue: one, current: null).Equals(Code(newValue: other, current: null), StringComparison.Ordinal).Should().Be(same);
        Code(newValue: null, current: one).Equals(Code(newValue: null, current: other), StringComparison.Ordinal).Should().Be(same);
    }

    private static EntityCollection Parties(string address) =>
        new([new Entity("activityparty") { ["addressused"] = address }]);

    private static string Code(object? newValue, object? current)
    {
        var state = new RecordState(Record, "a", Found: true, Version: 10,
            ReviewCode.HashValues(new Entity("account", Record) { ["column"] = current }, ["column"]));
        var change = new DataChange(DataChangeKind.Update, "account", [new Entity("account", Record) { ["column"] = newValue }]);
        return ReviewCode.Create("organization", change, [state]);
    }
}
