using Microsoft.Extensions.Logging;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>Keeps what is logged at the server's default level, warning and above.</summary>
internal sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
{
    public List<string> Messages { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel)) Messages.Add(formatter(state, exception));
    }
}
