using System.Text.Json;
using FluentAssertions;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests.Profiles;

public class JsonSerializationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    [Fact]
    public void EnvironmentConfig_RoundTrip_WithProtectionLevel()
    {
        var original = new EnvironmentConfig
        {
            Url = "https://test.crm.dynamics.com/",
            Label = "Test Environment",
            Type = EnvironmentType.Production,
            Color = EnvironmentColor.Red,
            Protection = ProtectionLevel.Production
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<EnvironmentConfig>(json, JsonOptions);

        deserialized.Should().NotBeNull();
        deserialized!.Url.Should().Be("https://test.crm.dynamics.com/");
        deserialized.Label.Should().Be("Test Environment");
        deserialized.Type.Should().Be(EnvironmentType.Production);
        deserialized.Color.Should().Be(EnvironmentColor.Red);
        deserialized.Protection.Should().Be(ProtectionLevel.Production);
    }

    [Fact]
    public void EnvironmentConfig_Protection_SerializesAsString()
    {
        var config = new EnvironmentConfig
        {
            Url = "https://test.crm.dynamics.com/",
            Protection = ProtectionLevel.Test
        };

        var json = JsonSerializer.Serialize(config, JsonOptions);

        json.Should().Contain("\"protection\": \"Test\"");
    }

    [Fact]
    public void EnvironmentConfig_Protection_DeserializesFromString()
    {
        var json = """
        {
            "url": "https://test.crm.dynamics.com/",
            "protection": "Development"
        }
        """;

        var config = JsonSerializer.Deserialize<EnvironmentConfig>(json, JsonOptions);

        config.Should().NotBeNull();
        config!.Protection.Should().Be(ProtectionLevel.Development);
    }

    [Fact]
    public void EnvironmentConfig_Protection_NullByDefault()
    {
        var config = new EnvironmentConfig
        {
            Url = "https://test.crm.dynamics.com/"
        };

        var json = JsonSerializer.Serialize(config, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<EnvironmentConfig>(json, JsonOptions);

        deserialized.Should().NotBeNull();
        deserialized!.Protection.Should().BeNull();
    }

}
