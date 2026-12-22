using FluentAssertions;
using PPDS.Cli.Services.PluginTraces;
using Xunit;

namespace PPDS.Cli.Tests.Services.PluginTraces;

/// <summary>#2364: a delete by name takes only that name; a list also takes names that contain it.</summary>
public class PluginTraceDeleteByNameTests
{
    private const string Assembly = ", Contoso.Plugins, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string Create = "Contoso.Plugins.Account_Create";

    private static PluginTraceTableFake Table()
    {
        var created = DateTime.UtcNow.AddHours(-1);
        return new PluginTraceTableFake(
        [
            new(Create + Assembly, created, "Create", "account"),
            new(Create + "Again" + Assembly, created, "CreateMultiple", "accountleads"),
            new("Contoso.Plugins.AccountXCreate" + Assembly, created, "Update", "contact"),
            new("Other." + Create + Assembly, created, "Update", "contact"),
        ]);
    }

    private static PluginTraceFilter By(string column, string value) => column switch
    {
        "type" => new PluginTraceFilter { TypeName = value },
        "message" => new PluginTraceFilter { MessageName = value },
        "entity" => new PluginTraceFilter { PrimaryEntity = value },
        _ => throw new ArgumentOutOfRangeException(nameof(column)),
    };

    [Theory]
    [InlineData("type", Create)]
    [InlineData("type", "contoso.plugins.account_create")]
    [InlineData("type", Create + Assembly)]
    [InlineData("message", "Create")]
    [InlineData("entity", "account")]
    public async Task Delete_TakesOnlyTheTraceWithThatName(string column, string value)
    {
        var table = Table();

        var deleted = await table.CreateService(TimeProvider.System).DeleteByFilterAsync(By(column, value));

        deleted.Should().Be(1);
        table.Rows.Select(r => r.TypeName).Should().HaveCount(3).And.NotContain(Create + Assembly);
    }

    [Theory]
    [InlineData("type", "Account_Create")]
    [InlineData("type", "Contoso.Plugins")]
    [InlineData("type", Create + ", Contoso")]
    [InlineData("message", "Creat")]
    [InlineData("entity", "accoun_")]
    public async Task Delete_WithAPartOfANameOrAWildcard_TakesNothing(string column, string value)
    {
        var table = Table();

        var deleted = await table.CreateService(TimeProvider.System).DeleteByFilterAsync(By(column, value));

        deleted.Should().Be(0);
        table.DeleteRequests.Should().Be(0);
    }

    [Theory]
    [InlineData("type", "Contoso.Plugins", 4)]
    [InlineData("message", "Create", 2)]
    [InlineData("entity", "account", 2)]
    public async Task List_AlsoTakesNamesThatContainTheValue(string column, string value, int expected)
    {
        var result = await Table().CreateService(TimeProvider.System).ListAsync(By(column, value));

        result.Items.Should().HaveCount(expected);
    }
}
