using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// Unit tests for <see cref="McpToolErrorHelper"/>.
/// Verifies finding H7: structured MCP tool errors (shakedown 2026-04-20).
/// </summary>
[Trait("Category", "Unit")]
public sealed class McpToolErrorHelperTests
{
    // ─── ThrowStructuredError(PpdsException) ────────────────────────────────

    [Fact]
    public void ThrowStructuredError_PpdsException_ThrowsMcpException()
    {
        // Arrange
        var ppds = new PpdsException("Solution.ListFailed", "Failed to list solutions.");

        // Act
        var act = () => McpToolErrorHelper.ThrowStructuredError(ppds);

        // Assert
        act.Should().Throw<McpException>();
    }

    [Fact]
    public void ThrowStructuredError_PpdsException_MessageIsValidJson()
    {
        // Arrange
        var ppds = new PpdsException("Solution.ListFailed", "Failed to list solutions.");

        // Act & Assert — message must parse as JSON
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(ppds));

        var json = ex.Message;
        var doc = JsonDocument.Parse(json); // throws if invalid JSON
        doc.Should().NotBeNull();
    }

    [Fact]
    public void ThrowStructuredError_PpdsException_JsonContainsErrorCode()
    {
        // Arrange
        var ppds = new PpdsException("Solution.GetFailed", "Failed to get solution.");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(ppds));

        // Assert
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.GetProperty("errorCode").GetString()
            .Should().Be("Solution.GetFailed");
    }

    [Fact]
    public void ThrowStructuredError_PpdsException_JsonContainsUserMessage()
    {
        // Arrange
        var ppds = new PpdsException("Solution.GetFailed", "The solution was not found.");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(ppds));

        // Assert
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.GetProperty("userMessage").GetString()
            .Should().Be("The solution was not found.");
    }

    [Fact]
    public void ThrowStructuredError_PpdsException_WithContext_JsonContainsContext()
    {
        // Arrange
        var ppds = new PpdsException(
            "Solution.ListFailed",
            "Failed.",
            new Dictionary<string, object> { ["filter"] = "my-solution" });

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(ppds));

        // Assert
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.TryGetProperty("context", out var contextEl).Should().BeTrue();
        contextEl.GetProperty("filter").GetString().Should().Be("my-solution");
    }

    [Fact]
    public void ThrowStructuredError_PpdsException_WithoutContext_JsonHasNoContextProperty()
    {
        // Arrange
        var ppds = new PpdsException("Solution.ListFailed", "Failed.");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(ppds));

        // Assert — context key must be absent when null
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.TryGetProperty("context", out _).Should().BeFalse();
    }

    // ─── ThrowStructuredError(Exception) ────────────────────────────────────

    [Fact]
    public void ThrowStructuredError_GenericException_ThrowsMcpException()
    {
        // Arrange
        var inner = new InvalidOperationException("network failure");

        // Act
        var act = () => McpToolErrorHelper.ThrowStructuredError(inner);

        // Assert
        act.Should().Throw<McpException>();
    }

    [Fact]
    public void ThrowStructuredError_GenericException_ErrorCodeIsOperationInternal()
    {
        // Arrange
        var inner = new InvalidOperationException("network failure");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(inner));

        // Assert
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.GetProperty("errorCode").GetString()
            .Should().Be(ErrorCodes.Operation.Internal);
    }

    [Fact]
    public void ThrowStructuredError_AFailureThatIsNoDefect_HasTheCodeOfTheCli()
    {
        // #1672. The exception's own text stays in the log.
        foreach (var (failure, code) in new (Exception, string)[]
        {
            (new TimeoutException("secret"), ErrorCodes.Connection.Timeout),
            (new HttpRequestException("secret"), ErrorCodes.Connection.Failed),
            (new IOException("secret"), ErrorCodes.Operation.FileAccessFailed),
            (new TimeoutException("secret") { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } }, ErrorCodes.Operation.WriteNotConfirmed),
            (new PpdsException(ErrorCodes.Plugin.SetStateFailed, "Not enabled.", new TimeoutException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } }), ErrorCodes.Operation.WriteNotConfirmed),
        })
        {
            var ex = Assert.Throws<McpException>(() =>
            {
                if (failure is PpdsException refusal) McpToolErrorHelper.ThrowStructuredError(refusal);
                else McpToolErrorHelper.ThrowStructuredError(failure);
            });

            JsonDocument.Parse(ex.Message).RootElement.GetProperty("errorCode").GetString().Should().Be(code);
            ex.Message.Should().NotContain("secret");
        }
    }

    [Fact]
    public void ThrowStructuredError_GenericException_DoesNotLeakInnerMessage()
    {
        // Arrange — inner exception detail must not appear in the MCP error payload
        var inner = new InvalidOperationException("very sensitive internal detail");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(inner));

        // Assert
        ex.Message.Should().NotContain("very sensitive internal detail");
    }

    [Fact]
    public void ThrowStructuredError_GenericException_JsonContainsSafeUserMessage()
    {
        // Arrange
        var inner = new Exception("some error");

        // Act
        var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(inner));

        // Assert
        var doc = JsonDocument.Parse(ex.Message);
        doc.RootElement.GetProperty("userMessage").GetString()
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async System.Threading.Tasks.Task ThrowStructuredError_UnreadableProfilesFile_CarriesItsCodeAndMessage()
    {
        // Arrange: a profiles file that cannot be read, in a temporary folder (#2001)
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ppds-mcp-profiles-" + System.Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var path = System.IO.Path.Combine(dir, "profiles.json");
            await System.IO.File.WriteAllTextAsync(path, "{ \"profiles\": [");
            using var store = new PPDS.Auth.Profiles.ProfileStore(path);
            var failure = await Assert.ThrowsAsync<PPDS.Auth.Profiles.ProfilesFileException>(() => store.LoadAsync());

            // Act
            var ex = Assert.Throws<McpException>(() => McpToolErrorHelper.ThrowStructuredError(failure));

            // Assert
            var doc = JsonDocument.Parse(ex.Message);
            doc.RootElement.GetProperty("errorCode").GetString().Should().Be(ErrorCodes.Validation.ProfilesFileInvalid);
            doc.RootElement.GetProperty("userMessage").GetString().Should().Contain(System.IO.Path.GetFullPath(path));
            System.IO.File.Exists(path).Should().BeTrue();
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }
}
