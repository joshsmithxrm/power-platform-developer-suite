using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PPDS.Cli.Infrastructure;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Logging;

public class ElapsedTimeConsoleFormatterTests
{
    [Fact]
    public void FormatterName_IsElapsed()
    {
        Assert.Equal("elapsed", ElapsedTimeConsoleFormatter.FormatterName);
    }

    [Fact]
    public void Write_IncludesElapsedTimePrefix()
    {
        // Arrange
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var logEntry = new LogEntry<string>(
            LogLevel.Information,
            "TestCategory",
            new EventId(0),
            "Test message",
            exception: null,
            formatter: (state, _) => state);

        // Act
        formatter.Write(logEntry, null, writer);
        var output = writer.ToString();

        // Assert
        Assert.StartsWith("[+", output);
        Assert.Contains("] info: TestCategory[0] Test message", output);
    }

    [Fact]
    public void Write_FormatsLogLevelCorrectly()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();

        var testCases = new[]
        {
            (LogLevel.Trace, "trce"),
            (LogLevel.Debug, "dbug"),
            (LogLevel.Information, "info"),
            (LogLevel.Warning, "warn"),
            (LogLevel.Error, "fail"),
            (LogLevel.Critical, "crit")
        };

        foreach (var (level, expected) in testCases)
        {
            using var writer = new StringWriter();
            var logEntry = new LogEntry<string>(
                level,
                "Test",
                new EventId(0),
                "Message",
                exception: null,
                formatter: (state, _) => state);

            formatter.Write(logEntry, null, writer);
            var output = writer.ToString();

            Assert.Contains($"] {expected}: Test[0]", output);
        }
    }

    [Fact]
    public void Write_IncludesException_WhenProvided()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var exception = new InvalidOperationException("Test exception");
        var logEntry = new LogEntry<string>(
            LogLevel.Error,
            "TestCategory",
            new EventId(0),
            "Error occurred",
            exception: exception,
            formatter: (state, _) => state);

        formatter.Write(logEntry, null, writer);
        var output = writer.ToString();

        Assert.Contains("Error occurred", output);
        Assert.Contains("InvalidOperationException", output);
        Assert.Contains("Test exception", output);
    }

    [Fact]
    public void Write_OmitsStackTrace_ByDefault()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        formatter.Write(ErrorEntry(Thrown(new InvalidOperationException("Test exception"))), null, writer);
        var output = writer.ToString();

        Assert.Contains("  System.InvalidOperationException: Test exception", output);
        Assert.DoesNotMatch(@"(?m)^\s+at\s", output);
    }

    [Fact]
    public void Write_NamesAPpdsExceptionByItsCode_WithoutStackTrace()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        formatter.Write(ErrorEntry(Thrown(new PPDS.Cli.Infrastructure.Errors.PpdsException("Some.Code", "Safe message."))), null, writer);
        var output = writer.ToString();

        Assert.Contains("  Some.Code: Safe message.", output);
        Assert.DoesNotMatch(@"(?m)^\s+at\s", output);
    }

    [Fact]
    public void Write_KeepsInnerExceptionMessages_WithoutStackTrace()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        // A wrapper whose own message says nothing about the cause, as the connection pool's does.
        var cause = Thrown(new ArgumentException("Profile ApplicationId is required"));
        var wrapper = Thrown(new InvalidOperationException("Failed to create seed after 3 attempts", cause));

        formatter.Write(ErrorEntry(wrapper), null, writer);
        var output = writer.ToString();

        Assert.Contains(
            "  System.InvalidOperationException: Failed to create seed after 3 attempts ---> System.ArgumentException: Profile ApplicationId is required",
            output);
        Assert.DoesNotMatch(@"(?m)^\s+at\s", output);
    }

    [Fact]
    public void Write_PutsAnExceptionWithLineBreaksInItsMessages_OnOneLine()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        // Dataverse fault messages carry line breaks; every form of break must be folded.
        var cause = Thrown(new ArgumentException("First line\r\nsecond line\rthird line"));
        var wrapper = Thrown(new InvalidOperationException("Outer line\n\nouter second line", cause));

        formatter.Write(ErrorEntry(wrapper), null, writer);
        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        // The log line itself, then the exception summary: exactly one line for the exception.
        Assert.Equal(2, lines.Length);
        Assert.Equal(
            "  System.InvalidOperationException: Outer line outer second line ---> System.ArgumentException: First line second line third line",
            lines[1]);
        Assert.DoesNotContain('\r', lines[1]);
        Assert.DoesNotContain('\n', lines[1]);
    }

    [Theory]
    [InlineData("\f")]
    [InlineData("\v")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void Write_FoldsControlAndUnicodeLineSeparators_IntoOneLine(string separator)
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var exception = Thrown(new InvalidOperationException($"first{separator}second"));

        formatter.Write(ErrorEntry(exception), null, writer);
        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.Equal("  System.InvalidOperationException: first second", lines[1]);
        Assert.DoesNotContain(separator, lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Write_LeadingLineBreakInMessage_DoesNotProduceDoubleSpaceAfterColon()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var exception = Thrown(new InvalidOperationException("\r\nStarts on next line\u2028"));

        formatter.Write(ErrorEntry(exception), null, writer);
        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.Equal("  System.InvalidOperationException: Starts on next line", lines[1]);
    }

    [Fact]
    public void Write_IncludesStackTrace_WhenAskedFor()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter { IncludeStackTrace = true };
        using var writer = new StringWriter();

        formatter.Write(ErrorEntry(Thrown(new InvalidOperationException("Test exception"))), null, writer);

        Assert.Matches(@"(?m)^\s+at\s", writer.ToString());
    }

    [Fact]
    public void Write_KeepsEveryAggregateBranchAndItsCauses_OnOneLine_WithoutStackTrace()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        // Concurrent work fails with one branch per failed item; each branch has its own cause.
        var first = Thrown(new InvalidOperationException(
            "First branch failed",
            Thrown(new TimeoutException("First cause"))));
        var later = Thrown(new PPDS.Cli.Infrastructure.Errors.PpdsException(
            "Later.Code",
            "Later line one\nlater line two",
            Thrown(new ArgumentException("Cause line one\r\ncause line two"))));
        var aggregate = Thrown(new AggregateException("Parallel work failed", first, later));

        formatter.Write(ErrorEntry(aggregate), null, writer);
        var output = writer.ToString();
        var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        // The log line itself, then the exception summary: exactly one line for the whole tree.
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("  System.AggregateException: Parallel work failed", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(
            " ---> System.InvalidOperationException: First branch failed ---> System.TimeoutException: First cause" +
            " ---> Later.Code: Later line one later line two ---> System.ArgumentException: Cause line one cause line two",
            lines[1],
            StringComparison.Ordinal);
        Assert.DoesNotContain('\r', lines[1]);
        Assert.DoesNotContain('\n', lines[1]);
        Assert.DoesNotMatch(@"(?m)^\s+at\s", output);
    }

    [Fact]
    public void Write_WritesAnAggregateExactlyAsToString_WhenStackTraceIsAskedFor()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter { IncludeStackTrace = true };
        using var writer = new StringWriter();

        // Never thrown, so the expected text has no machine-dependent stack frames.
        var aggregate = new AggregateException(
            "Parallel work failed",
            new InvalidOperationException("First branch failed", new TimeoutException("First cause")),
            new PPDS.Cli.Infrastructure.Errors.PpdsException(
                "Later.Code",
                "Later line one\nlater line two",
                new ArgumentException("Cause line one\r\ncause line two")));

        formatter.Write(ErrorEntry(aggregate), null, writer);
        var output = writer.ToString();
        var exceptionStart = output.IndexOf(Environment.NewLine, StringComparison.Ordinal) + Environment.NewLine.Length;

        Assert.Equal(aggregate + Environment.NewLine, output.Substring(exceptionStart));
    }

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private static LogEntry<string> ErrorEntry(Exception exception) => new(
        LogLevel.Error,
        "TestCategory",
        new EventId(0),
        "Error occurred",
        exception: exception,
        formatter: (state, _) => state);

    [Fact]
    public void Write_DoesNothing_WhenFormatterReturnsNull()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var logEntry = new LogEntry<string>(
            LogLevel.Information,
            "TestCategory",
            new EventId(0),
            "Message",
            exception: null,
            formatter: (_, _) => null!);

        formatter.Write(logEntry, null, writer);
        var output = writer.ToString();

        Assert.Empty(output);
    }

    [Fact]
    public void Write_IncludesEventId()
    {
        OperationClock.Start();
        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var logEntry = new LogEntry<string>(
            LogLevel.Information,
            "TestCategory",
            new EventId(42),
            "Test message",
            exception: null,
            formatter: (state, _) => state);

        formatter.Write(logEntry, null, writer);
        var output = writer.ToString();

        Assert.Contains("TestCategory[42]", output);
    }

    [Fact]
    public void Write_UsesOperationClockElapsed()
    {
        // Start clock and wait a bit to ensure non-zero elapsed
        OperationClock.Start();
        Thread.Sleep(100);

        var formatter = new ElapsedTimeConsoleFormatter();
        using var writer = new StringWriter();

        var logEntry = new LogEntry<string>(
            LogLevel.Information,
            "Test",
            new EventId(0),
            "Message",
            exception: null,
            formatter: (state, _) => state);

        formatter.Write(logEntry, null, writer);
        var output = writer.ToString();

        // Should have a timestamp that's not [+00:00:00.000]
        // The pattern should be [+HH:mm:ss.fff] where HH is total hours (can exceed 24)
        Assert.Matches(@"\[\+\d{2,}:\d{2}:\d{2}\.\d{3}\]", output);
    }
}
