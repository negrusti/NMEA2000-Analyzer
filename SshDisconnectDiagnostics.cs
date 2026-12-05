using Microsoft.Extensions.Logging;

namespace NMEA2000Analyzer;

// SSH.NET's command task replaces a server disconnect reason with a generic "host machine" error.
// Capture only the server's disconnect record; never enable protocol, authentication, or payload logging.
internal sealed class SshDisconnectDiagnostics(Action<string> report) : ILoggerFactory, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
        string? reason = null, description = null;
        foreach (var field in fields)
        {
            if (field.Key == "ReasonCode") reason = field.Value?.ToString();
            if (field.Key == "MessageDescription") description = field.Value?.ToString();
        }
        if (reason != null && description != null)
            report($"SSH server ended the session: {description} ({reason}).");
    }
}
