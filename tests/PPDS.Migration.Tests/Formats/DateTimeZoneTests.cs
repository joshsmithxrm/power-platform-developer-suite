using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Formats;

/// <summary>Runs alone, because its tests change the process's local time zone.</summary>
[CollectionDefinition("Local time zone", DisableParallelization = true)]
public class LocalTimeZoneCollection
{
}

/// <summary>#2116: an exported date does not depend on the time zone of the machine that exports it.</summary>
[Trait("Category", "Unit")]
[Collection("Local time zone")]
public class DateTimeZoneTests
{
    private static readonly DateTime DateOnly = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly DateTime ZoneIndependent = new(2026, 12, 31, 23, 30, 0, DateTimeKind.Unspecified);
    private static readonly DateTime Instant = new(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(9)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-8)]
    public async Task DataXml_KeepsTheDateAndTime(int offsetHours)
    {
        using var zone = new LocalZone(offsetHours);
        using var file = new MemoryStream();

        await new CmtDataWriter().WriteAsync(CreateData(), file);

        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        using var entry = archive.GetEntry("data.xml")!.Open();
        var fields = XDocument.Load(entry).Descendants("field")
            .ToDictionary(f => f.Attribute("name")!.Value, f => f.Attribute("value")!.Value);
        fields["birthdate"].Should().Be("2026-01-15T00:00:00.0000000Z");
        fields["new_walltime"].Should().Be("2026-12-31T23:30:00.0000000Z");
        fields["createdon"].Should().Be("2026-01-15T10:30:00.0000000Z");
        fields["new_local"].Should().Be("2026-01-15T10:30:00.0000000Z");
    }

    [Theory]
    [InlineData(9)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-8)]
    public async Task Json_KeepsTheDateAndTime(int offsetHours)
    {
        using var zone = new LocalZone(offsetHours);
        using var file = new MemoryStream();

        await new JsonDataWriter().WriteAsync(CreateData(), file);

        using var json = JsonDocument.Parse(file.ToArray());
        var fields = json.RootElement.GetProperty("entities")[0].GetProperty("records")[0].GetProperty("fields");
        string? Value(string name) => fields.GetProperty(name).GetProperty("value").GetString();
        Value("birthdate").Should().Be("2026-01-15T00:00:00Z");
        Value("new_walltime").Should().Be("2026-12-31T23:30:00Z");
        Value("createdon").Should().Be("2026-01-15T10:30:00Z");
        Value("new_local").Should().Be("2026-01-15T10:30:00Z");
    }

    private static MigrationData CreateData()
    {
        var contact = new Entity("contact", Guid.NewGuid())
        {
            ["birthdate"] = DateOnly,
            ["new_walltime"] = ZoneIndependent,
            ["createdon"] = Instant,
            ["new_local"] = Instant.ToLocalTime()
        };
        return new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = new List<EntitySchema>
                {
                    new()
                    {
                        LogicalName = "contact",
                        PrimaryIdField = "contactid",
                        Fields = contact.Attributes.Keys
                            .Select(name => new FieldSchema { LogicalName = name, Type = "datetime" }).ToList()
                    }
                }
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["contact"] = new List<Entity> { contact } }
        };
    }

    /// <summary>
    /// Sets the zone that <see cref="DateTime.ToUniversalTime"/> uses. .NET has no public way to do this in a running
    /// process, and a build machine is usually on UTC, where the defect would not show.
    /// </summary>
    private sealed class LocalZone : IDisposable
    {
        public LocalZone(int offsetHours)
        {
            var offset = TimeSpan.FromHours(offsetHours);
            var zone = TimeZoneInfo.CreateCustomTimeZone($"test{offsetHours}", offset, null, null);
            _ = TimeZoneInfo.Local;
            var cache = typeof(TimeZoneInfo).GetField("s_cachedData", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            cache.GetType().GetField("_localTimeZone", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cache, zone);
            new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Local).ToUniversalTime()
                .Should().Be(new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc) - offset, "the test must run in the zone it names");
        }

        public void Dispose() => TimeZoneInfo.ClearCachedData();
    }
}
