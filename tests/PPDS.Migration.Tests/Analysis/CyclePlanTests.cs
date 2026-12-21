using FluentAssertions;
using PPDS.Migration.Analysis;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Analysis;

/// <summary>
/// Plans for schemas whose tables refer to each other (#2043): every table appears exactly once across the tiers,
/// and every lookup whose target table is not written in an earlier tier is deferred, so no first write refers
/// to a record that is not yet written.
/// </summary>
[Trait("Category", "Unit")]
public class CyclePlanTests
{
    /// <summary>The schemas of the issue's table, then a three-table cycle in which one table refers to itself.</summary>
    public static TheoryData<string> SchemaNames => new()
    {
        "self-referencing account in a cycle with contact",
        "customer lookup and plain lookup from contact",
        "self-referencing account, customer lookup from contact",
        "two-table cycle",
        "three-table cycle, one table refers to itself",
        "three-table cycle, middle table refers to itself, with tables before and after"
    };

    internal static MigrationSchema SchemaNamed(string name) => name switch
    {
        "self-referencing account in a cycle with contact" => Schema(
            Table("account", ("parentaccountid", "lookup", "account"), ("primarycontactid", "lookup", "contact")),
            Table("contact", ("parentcustomerid", "lookup", "account"))),
        "customer lookup and plain lookup from contact" => Schema(
            Table("account", ("primarycontactid", "lookup", "contact")),
            Table("contact", ("parentcustomerid", "customer", "account|contact"), ("new_accountid", "lookup", "account"))),
        "self-referencing account, customer lookup from contact" => Schema(
            Table("account", ("parentaccountid", "lookup", "account"), ("primarycontactid", "lookup", "contact")),
            Table("contact", ("parentcustomerid", "customer", "account|contact"))),
        "two-table cycle" => Schema(
            Table("account", ("primarycontactid", "lookup", "contact")),
            Table("contact", ("new_accountid", "lookup", "account"))),
        "three-table cycle, one table refers to itself" => Schema(
            Table("new_a", ("new_parentid", "lookup", "new_a"), ("new_bid", "lookup", "new_b")),
            Table("new_b", ("new_cid", "lookup", "new_c")),
            Table("new_c", ("new_aid", "lookup", "new_a"))),
        "three-table cycle, middle table refers to itself, with tables before and after" => Schema(
            Table("systemuser"),
            Table("new_a", ("new_bid", "lookup", "new_b"), ("ownerid", "owner", "systemuser")),
            Table("new_b", ("new_parentid", "lookup", "new_b"), ("new_cid", "lookup", "new_c")),
            Table("new_c", ("new_aid", "lookup", "new_a")),
            Table("new_d", ("new_aid", "lookup", "new_a"), ("new_cid", "lookup", "new_c"))),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    [Theory]
    [MemberData(nameof(SchemaNames))]
    public void Build_EveryTableAppearsExactlyOnceAcrossTheTiers(string schemaName)
    {
        var schema = SchemaNamed(schemaName);

        var graph = new DependencyGraphBuilder().Build(schema);
        var plan = new ExecutionPlanBuilder().Build(graph, schema);

        var expected = schema.Entities.Select(e => e.LogicalName).ToList();
        graph.Tiers.SelectMany(t => t).Should().BeEquivalentTo(expected, because: Describe(graph));
        plan.Tiers.SelectMany(t => t.Entities).Should().BeEquivalentTo(expected, because: Describe(plan));
    }

    [Theory]
    [MemberData(nameof(SchemaNames))]
    public void Build_NoFirstWriteRefersToATableNotWrittenInAnEarlierTier(string schemaName)
    {
        var schema = SchemaNamed(schemaName);

        var graph = new DependencyGraphBuilder().Build(schema);
        var plan = new ExecutionPlanBuilder().Build(graph, schema);

        UnsafeLookups(schema, plan).Should().BeEmpty(because: Describe(plan));
    }

    [Fact]
    public void Build_SelfReferencingTableInACycle_DefersItsSelfLookupAndItsLookupToALaterTable()
    {
        // The issue's first schema: the plan deferred only account.parentaccountid and sent primarycontactid in
        // account's first write, while contact was written in the same tier.
        var schema = SchemaNamed("self-referencing account in a cycle with contact");

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.Should().HaveCount(2, because: Describe(plan));
        plan.DeferredFields["account"].Should().Contain("parentaccountid");
        TierOf(plan, "account").Should().NotBe(TierOf(plan, "contact"));
        if (TierOf(plan, "account") < TierOf(plan, "contact"))
        {
            plan.DeferredFields["account"].Should().Contain("primarycontactid");
        }
        else
        {
            plan.DeferredFields["contact"].Should().Contain("parentcustomerid");
        }
    }

    [Fact]
    public void Build_TwoTableCycle_TablesGoInSuccessiveTiersAndOnlyTheForwardLookupIsDeferred()
    {
        // Unverified point 1 of the issue: both tables were planned in one tier and only one direction deferred,
        // so the other direction's first write could refer to a record of the other table not yet written.
        var schema = SchemaNamed("two-table cycle");

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.Select(t => t.Entities).Should().BeEquivalentTo(
            new[] { new[] { "account" }, new[] { "contact" } },
            options => options.WithStrictOrdering(),
            because: Describe(plan));
        plan.DeferredFields.Should().ContainKey("account").WhoseValue.Should().Equal("primarycontactid");
        plan.DeferredFields.Should().NotContainKey("contact");
    }

    [Fact]
    public void Build_CustomerLookupInACycle_IsDeferredAndCountedPerTarget()
    {
        // Unverified point 2 of the issue: the customer lookup "account|contact" was compared as one string, so it
        // was never deferred, although it can point at a contact written in the same batch (a self-reference).
        var schema = SchemaNamed("self-referencing account, customer lookup from contact");

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.DeferredFields.Should().ContainKey("contact", because: Describe(plan))
            .WhoseValue.Should().Contain("parentcustomerid");
        plan.DeferredFields["account"].Should().Contain("parentaccountid");
    }

    [Theory]
    [InlineData("new_activity")]
    [InlineData("a_activity")] // sorts before "contact"
    public void Build_PartylistInACycle_TheTableItNamesIsWrittenFirst(string activityTable)
    {
        // A partylist column is never deferred, so the table it names must be in an earlier tier than the table that
        // carries it, whatever the tables are called.
        var schema = Schema(
            Table(activityTable, ("new_parties", "partylist", $"{activityTable}|contact")),
            Table("contact", ("new_activityid", "lookup", activityTable)));

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.Select(t => t.Entities).Should().BeEquivalentTo(
            new[] { new[] { "contact" }, new[] { activityTable } },
            options => options.WithStrictOrdering(),
            because: Describe(plan));
        plan.DeferredFields.Should().ContainKey("contact").WhoseValue.Should().Equal("new_activityid");
        plan.DeferredFields.Should().NotContainKey(activityTable);
    }

    [Fact]
    public void Build_LookupToAnEarlierTier_IsNotDeferred()
    {
        var schema = Schema(
            Table("account"),
            Table("contact", ("parentcustomerid", "customer", "account")));

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.Should().HaveCount(2);
        plan.DeferredFields.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_RequiredParentPrecedesChildDespiteMoreOptionalLinks(bool reverse)
    {
        var account = Table("account", ("primarycontactid", "lookup", "CONTACT"));
        account.Fields.Single().IsRequired = true;
        var contact = Table("contact", ("new_accountid", "lookup", "account"), ("new_secondid", "lookup", "account"));
        var schema = reverse ? Schema(contact, account) : Schema(account, contact);

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.SelectMany(t => t.Entities).Should().Equal("contact", "account");
        plan.DeferredFields.Should().NotContainKey("account");
        plan.DeferredFields["contact"].Should().BeEquivalentTo(new[] { "new_accountid", "new_secondid" });
    }

    [Fact]
    public void Build_RequiredChainDefersOnlyTheOptionalBackEdge()
    {
        var child = Table("a", ("bid", "lookup", "b"));
        var parent = Table("b", ("cid", "lookup", "c"));
        child.Fields.Single().IsRequired = true;
        parent.Fields.Single().IsRequired = true;
        var schema = Schema(child, parent, Table("c", ("aid", "lookup", "a")));

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.SelectMany(t => t.Entities).Should().Equal("c", "b", "a");
        plan.DeferredFields.Should().ContainSingle();
        plan.DeferredFields["c"].Should().Equal("aid");
    }

    [Fact]
    public void Build_RequiredPolymorphicTargetDoesNotForceAFixedParentToBeWrittenLate()
    {
        var account = Table("account", ("primarycontactid", "lookup", "contact"));
        var contact = Table("contact", ("parentcustomerid", "customer", "account | contact | lead"));
        account.Fields.Single().IsRequired = true;
        contact.Fields.Single().IsRequired = true;
        var schema = Schema(account, contact, Table("lead"));

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        // A contact referencing a lead here would satisfy both required fields.
        plan.Tiers.SelectMany(t => t.Entities).Should().Equal("lead", "contact", "account");
        plan.DeferredFields.Should().ContainSingle().Which.Key.Should().Be("contact");
    }

    [Fact]
    public void Build_MutualRequiredAndSelfLinksRemainForRowValidation()
    {
        var account = Table("account", ("primarycontactid", "lookup", "contact"), ("parentid", "lookup", "account"));
        var contact = Table("contact", ("new_accountid", "lookup", "account"));
        foreach (var field in account.Fields.Concat(contact.Fields))
        {
            field.IsRequired = true;
        }

        var schema = Schema(contact, account);
        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        // The archive's flag only guides the order. What waits is decided per record, with the target's metadata.
        plan.Tiers.SelectMany(t => t.Entities).Should().Equal("account", "contact");
        plan.DeferredFields["account"].Should().BeEquivalentTo(new[] { "primarycontactid", "parentid" });
        plan.DeferredFields.Should().NotContainKey("contact");
    }

    [Fact]
    public void Build_IndependentCyclesHaveStableTierOrder()
    {
        var schema = Schema(
            Table("d", ("cid", "lookup", "c")), Table("c", ("did", "lookup", "d")),
            Table("b", ("aid", "lookup", "a")), Table("a", ("bid", "lookup", "b")));

        var plan = new ExecutionPlanBuilder().Build(new DependencyGraphBuilder().Build(schema), schema);

        plan.Tiers.Should().HaveCount(2);
        plan.Tiers[0].Entities.Should().Equal("a", "c");
        plan.Tiers[1].Entities.Should().Equal("b", "d");
    }

    [Fact]
    public void Build_ManyGeneratedSchemas_EachTableOnceAndNoUnsafeLookup()
    {
        // Generated schemas of up to seven tables with plain, customer and owner lookups, some to tables outside
        // the schema. The planner must never fall back to one tier for everything.
        var random = new Random(2043);
        for (var run = 0; run < 1000; run++)
        {
            var count = random.Next(1, 8);
            var names = Enumerable.Range(0, count).Select(i => $"t{i}").ToList();
            var tables = names.Select(name =>
            {
                var lookups = Enumerable.Range(0, random.Next(0, 4)).Select(f =>
                {
                    var targets = Enumerable.Range(0, random.Next(1, 3))
                        .Select(_ => random.Next(0, 10) == 0 ? "outside" : names[random.Next(count)])
                        .Distinct()
                        .ToArray();
                    var type = random.Next(0, 8) == 0 ? "partylist"
                        : targets.Length > 1 ? "customer"
                        : random.Next(0, 5) == 0 ? "owner" : "lookup";
                    return ($"{name}_f{f}", type, string.Join("|", targets));
                }).ToArray();
                return Table(name, lookups);
            }).ToArray();
            var schema = Schema(tables);

            var graph = new DependencyGraphBuilder().Build(schema);
            var plan = new ExecutionPlanBuilder().Build(graph, schema);

            var because = $"run {run}: {DescribeSchema(schema)} => {Describe(plan)}";
            plan.Tiers.SelectMany(t => t.Entities).Should().BeEquivalentTo(names, because: because);
            UnsafeLookups(schema, plan).Should().BeEmpty(because: because);
            var partylists = schema.Entities.SelectMany(e => e.Fields
                .Where(f => f.Type == "partylist")
                .Select(f => (e.LogicalName, f.LogicalName)));
            foreach (var (table, field) in partylists)
            {
                if (plan.DeferredFields.TryGetValue(table, out var deferred))
                {
                    deferred.Should().NotContain(field, because: because);
                }
            }
        }
    }

    /// <summary>
    /// Lookups that a first write would send although their target table is not written in an earlier tier:
    /// each is "table.field -> target".
    /// </summary>
    internal static List<string> UnsafeLookups(MigrationSchema schema, ExecutionPlan plan)
    {
        var unsafeLookups = new List<string>();
        foreach (var table in schema.Entities)
        {
            var ownTier = TierOf(plan, table.LogicalName);
            plan.DeferredFields.TryGetValue(table.LogicalName, out var deferred);
            // A partylist column is never deferred (the deferred phase writes only single lookups).
            foreach (var field in table.Fields.Where(f =>
                         f.IsLookup && !string.IsNullOrEmpty(f.LookupEntity) && f.Type != "partylist"))
            {
                if (deferred != null && deferred.Contains(field.LogicalName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var target in field.LookupEntity!.Split('|').Select(t => t.Trim()))
                {
                    var targetTier = TierOf(plan, target);
                    if (targetTier >= 0 && targetTier >= ownTier)
                    {
                        unsafeLookups.Add($"{table.LogicalName}.{field.LogicalName} -> {target}");
                    }
                }
            }
        }

        return unsafeLookups;
    }

    internal static int TierOf(ExecutionPlan plan, string table)
    {
        foreach (var tier in plan.Tiers)
        {
            if (tier.Entities.Contains(table, StringComparer.OrdinalIgnoreCase))
            {
                return tier.TierNumber;
            }
        }

        return -1;
    }

    internal static string Describe(DependencyGraph graph) =>
        "graph tiers " + string.Join(" ", graph.Tiers.Select(t => $"[{string.Join(", ", t)}]"));

    internal static string Describe(ExecutionPlan plan) =>
        "plan tiers " + string.Join(" ", plan.Tiers.Select(t => $"[{string.Join(", ", t.Entities)}]")) +
        "; deferred " + string.Join("; ", plan.DeferredFields.Select(d => $"{d.Key}: {string.Join(", ", d.Value)}"));

    private static string DescribeSchema(MigrationSchema schema) =>
        string.Join(" ", schema.Entities.Select(e =>
            $"{e.LogicalName}{{{string.Join(", ", e.Fields.Select(f => $"{f.LogicalName}->{f.LookupEntity}"))}}}"));

    internal static EntitySchema Table(string name, params (string Field, string Type, string Target)[] lookups) => new()
    {
        LogicalName = name,
        DisplayName = name,
        PrimaryIdField = $"{name}id",
        Fields = lookups
            .Select(l => new FieldSchema { LogicalName = l.Field, Type = l.Type, LookupEntity = l.Target })
            .ToList()
    };

    internal static MigrationSchema Schema(params EntitySchema[] tables) => new() { Entities = tables.ToList() };
}
