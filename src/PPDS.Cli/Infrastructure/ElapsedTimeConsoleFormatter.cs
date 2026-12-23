using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Migration.Progress;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Options for <see cref="ElapsedTimeConsoleFormatter"/>.
/// </summary>
public sealed class ElapsedTimeConsoleFormatterOptions : ConsoleFormatterOptions
{
    /// <summary>
    /// Gets or sets whether a logged exception is written in full, with its stack trace.
    /// When false (the default), only the exception's error code or type and its message are written.
    /// The CLI sets it for <c>--debug</c>.
    /// </summary>
    public bool IncludeStackTrace { get; set; }
}

/// <summary>
/// Console formatter that displays elapsed time from operation start instead of wall clock time.
/// Format: [+HH:mm:ss.fff] level: Category[EventId] Message
/// </summary>
/// <remarks>
/// Uses <see cref="OperationClock"/> for elapsed time to stay synchronized with
/// <see cref="ConsoleProgressReporter"/>.
/// </remarks>
public sealed class ElapsedTimeConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "elapsed";

    private readonly IOptionsMonitor<ElapsedTimeConsoleFormatterOptions>? _options;

    public ElapsedTimeConsoleFormatter() : base(FormatterName)
    {
    }

    /// <summary>
    /// Creates the formatter with options (used when the formatter is registered with the console logger).
    /// </summary>
    public ElapsedTimeConsoleFormatter(IOptionsMonitor<ElapsedTimeConsoleFormatterOptions> options) : base(FormatterName)
    {
        _options = options;
    }

    /// <summary>
    /// Gets or sets whether a logged exception is written with its stack trace when no options are supplied.
    /// </summary>
    public bool IncludeStackTrace { get; init; }

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null)
            return;

        var elapsed = OperationClock.Elapsed;
        var totalHours = (int)elapsed.TotalHours;
        var timestamp = $"[+{totalHours:D2}:{elapsed.Minutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}]";

        var logLevel = GetLogLevelString(logEntry.LogLevel);
        var category = logEntry.Category;
        var eventId = logEntry.EventId.Id;

        textWriter.Write(timestamp);
        textWriter.Write(' ');
        textWriter.Write(logLevel);
        textWriter.Write(": ");
        textWriter.Write(category);
        textWriter.Write('[');
        textWriter.Write(eventId);
        textWriter.Write(']');
        textWriter.Write(' ');
        textWriter.WriteLine(message);

        if (logEntry.Exception != null)
        {
            var includeStackTrace = _options?.CurrentValue.IncludeStackTrace ?? IncludeStackTrace;
            textWriter.WriteLine(includeStackTrace
                ? logEntry.Exception.ToString()
                : DescribeWithoutStackTrace(logEntry.Exception));
        }
    }

    /// <summary>
    /// One line naming the failure and each inner exception (every branch of an aggregate, depth-first,
    /// each followed by its own causes) by error code (or exception type) and
    /// message, joined by " ---> " as in <see cref="Exception.ToString"/>; no stack frames.
    /// </summary>
    private static string DescribeWithoutStackTrace(Exception exception)
    {
        var parts = new List<string>();
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            parts.Add(current is PpdsException ppds
                ? $"{ppds.ErrorCode}: {OnOneLine(ppds.UserMessage)}"
                : $"{current.GetType().FullName}: {OnOneLine(current.Message)}");

            if (current is AggregateException aggregate)
            {
                // Pushed in reverse so branches are written in order. An exception shared by several
                // branches is written under each of them, as Exception.ToString() does.
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    pending.Push(aggregate.InnerExceptions[i]);
                }
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }

        return "  " + string.Join(" ---> ", parts);
    }

    /// <summary>
    /// Replaces each run of line-breaking characters (CR, LF, FF, VT, NEL, LS, PS) with one space
    /// and trims leading/trailing line breaks so the summary stays on one line without extra padding.
    /// </summary>
    private static string OnOneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim('\r', '\n', '\f', '\v', '\u0085', '\u2028', '\u2029');
        return System.Text.RegularExpressions.Regex.Replace(trimmed, "[\r\n\f\v\u0085\u2028\u2029]+", " ");
    }

    private static string GetLogLevelString(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => logLevel.ToString().ToLowerInvariant()
    };
}
