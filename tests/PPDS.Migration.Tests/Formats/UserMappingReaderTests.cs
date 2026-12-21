using System.Text;
using FluentAssertions;
using PPDS.Migration.Formats;
using Xunit;

namespace PPDS.Migration.Tests.Formats;

public class UserMappingReaderTests
{
    [Theory]
    [InlineData("<mappings>{0}</mappings>")]
    [InlineData("<userMappings>{0}</userMappings>")]
    [InlineData("<mappings xmlns='urn:unrecognized'>{0}</mappings>")]
    [InlineData("<other {1}>{2}</other>")]
    [InlineData("<mappings {1}><identityConflict sourceId='{3}' useCurrentUser='true'>{4}</identityConflict></mappings>")]
    [InlineData("<mappings {1}>{2}<wrapped>{4}</wrapped></mappings>")]
    [InlineData("<mappings {1}>{2}<nested identityConflictCount='0'/></mappings>")]
    [InlineData("<mappings {1}>{2}<mapping xmlns='urn:ignored' sourceId='{3}' targetId='{5}'/></mappings>")]
    [InlineData("<mappings {1}><identityConflict sourceId='{3}' useCurrentUser='true' targetId='{5}'/></mappings>")]
    [InlineData("<mappings {1}><identityConflict sourceId='{3}'/><mapping sourceId='{3}' targetId='{5}' useCurrentUser='true'/></mappings>")]
    [InlineData("<mappings {1} targetId='{5}'>{2}</mappings>")]
    [InlineData("<mappings {1}>{2}useCurrentUser=false</mappings>")]
    [InlineData("<mappings {1}><identityConflict sourceId='{3}' useCurrentUser='true' TargetId='{5}'/></mappings>")]
    public async Task ReadAsync_RejectsMisplacedConflictDecisions(string template)
    {
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        var index = $"identityConflictCount='1' identityConflictSources='{source}'";
        var marker = $"<identityConflict sourceId='{source}' useCurrentUser='true'/>";
        var mapping = $"<mapping sourceId='{source}' targetId='{target}'/>";
        var xml = string.Format(template, $"<mappings {index}>{marker}</mappings>", index, marker, source, mapping, target);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        await Assert.ThrowsAsync<InvalidDataException>(() => new UserMappingReader().ReadAsync(stream));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictDecisionsSurviveDefaultJsonRoundTrip(bool acknowledge)
    {
        var source = Guid.NewGuid();
        var xml = $"<mappings identityConflictCount='1' identityConflictSources='{source}'>" +
            $"<identityConflict sourceId='{source}' useCurrentUser='{acknowledge}'/></mappings>";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var original = await new UserMappingReader().ReadAsync(stream);
        var json = System.Text.Json.JsonSerializer.Serialize(original);
        var copy = System.Text.Json.JsonSerializer.Deserialize<PPDS.Migration.Models.UserMappingCollection>(json);
        Assert.Equal(acknowledge, Assert.Single(copy!.IdentityConflicts).Value);
        Assert.True(copy.IdentityConflicts.ContainsKey(source));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<identityConflict/>")]
    [InlineData("<identityConflict sourceId='bad'/>")]
    [InlineData("<identityConflict sourceId='00000000-0000-0000-0000-000000000000'/>")]
    [InlineData("<identityConflict sourceId='{0}' useCurrentUser='yes'/>")]
    [InlineData("<identityConflict sourceId='{0}'/><identityConflict sourceId='{0}'/>")]
    [InlineData("<identityConflict sourceId='{0}'/><mapping sourceId='{0}' targetId='00000000-0000-0000-0000-000000000000'/>")]
    [InlineData("<identityConflict sourceId='{0}' useCurrentUser='true'/><mapping sourceId='{0}' targetId='{1}'/>")]
    [InlineData("<identityConflict sourceId='{0}'/><mapping sourceId='{0}' targetId='{1}'/><mapping sourceId='{0}' targetId='{2}'/>")]
    public async Task IdentityConflict_RejectsMissingOrContradictoryDecisions(string elements)
    {
        var sourceId = Guid.NewGuid();
        var xml = $"<mappings identityConflictCount='1' identityConflictSources='{sourceId}'>" +
            string.Format(elements, sourceId, Guid.NewGuid(), Guid.NewGuid()) + "</mappings>";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        await Assert.ThrowsAsync<InvalidDataException>(() => new UserMappingReader().ReadAsync(stream));
    }

    [Fact]
    public async Task ReadAsync_ParsesUserMappings()
    {
        var sourceId1 = Guid.NewGuid();
        var targetId1 = Guid.NewGuid();
        var sourceId2 = Guid.NewGuid();
        var targetId2 = Guid.NewGuid();

        var xml = $@"<?xml version=""1.0""?>
<userMappings>
  <mapping sourceId=""{sourceId1}"" sourceName=""source1@example.com"" targetId=""{targetId1}"" targetName=""target1@example.com"" />
  <mapping sourceId=""{sourceId2}"" sourceName=""source2@example.com"" targetId=""{targetId2}"" targetName=""target2@example.com"" />
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.Mappings.Should().HaveCount(2);
        collection.Mappings[sourceId1].SourceUserId.Should().Be(sourceId1);
        collection.Mappings[sourceId1].SourceUserName.Should().Be("source1@example.com");
        collection.Mappings[sourceId1].TargetUserId.Should().Be(targetId1);
        collection.Mappings[sourceId1].TargetUserName.Should().Be("target1@example.com");
    }

    [Fact]
    public async Task ReadAsync_ParsesDefaultUserId()
    {
        var defaultId = Guid.NewGuid();

        var xml = $@"<?xml version=""1.0""?>
<userMappings defaultUserId=""{defaultId}"">
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.DefaultUserId.Should().Be(defaultId);
    }

    [Fact]
    public async Task ReadAsync_ParsesUseCurrentUserAsDefault()
    {
        var xml = @"<?xml version=""1.0""?>
<userMappings useCurrentUserAsDefault=""false"">
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.UseCurrentUserAsDefault.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_UseCurrentUserAsDefault_DefaultsToTrue()
    {
        var xml = @"<?xml version=""1.0""?>
<userMappings>
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.UseCurrentUserAsDefault.Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_SkipsInvalidMappings()
    {
        var validSourceId = Guid.NewGuid();
        var validTargetId = Guid.NewGuid();

        var xml = $@"<?xml version=""1.0""?>
<userMappings>
  <mapping sourceId=""{validSourceId}"" targetId=""{validTargetId}"" />
  <mapping sourceId=""invalid-guid"" targetId=""{Guid.NewGuid()}"" />
  <mapping sourceId=""{Guid.NewGuid()}"" targetId=""invalid-guid"" />
  <mapping targetId=""{Guid.NewGuid()}"" />
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.Mappings.Should().HaveCount(1);
        collection.Mappings[validSourceId].TargetUserId.Should().Be(validTargetId);
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenStreamIsNull()
    {
        var reader = new UserMappingReader();

        var act = async () => await reader.ReadAsync((Stream)null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenPathIsNull()
    {
        var reader = new UserMappingReader();

        var act = async () => await reader.ReadAsync((string)null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenFileNotFound()
    {
        var reader = new UserMappingReader();

        var act = async () => await reader.ReadAsync("nonexistent.xml");

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task ReadAsync_HandlesUseCurrentUserAsDefault_WithValue1()
    {
        var xml = @"<?xml version=""1.0""?>
<userMappings useCurrentUserAsDefault=""1"">
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.UseCurrentUserAsDefault.Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_HandlesEmptyMappings()
    {
        var xml = @"<?xml version=""1.0""?>
<userMappings>
</userMappings>";

        var reader = new UserMappingReader();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var collection = await reader.ReadAsync(stream);

        collection.Mappings.Should().BeEmpty();
        collection.DefaultUserId.Should().BeNull();
        collection.UseCurrentUserAsDefault.Should().BeTrue();
    }
}
