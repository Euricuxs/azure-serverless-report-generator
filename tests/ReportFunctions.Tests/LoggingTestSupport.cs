using Microsoft.Extensions.Logging;

namespace ReportFunctions.Tests;

internal sealed record CapturedLog(
    LogLevel Level,
    EventId EventId,
    IReadOnlyDictionary<string, object?> Properties,
    Exception? Exception,
    string Message)
{
    public object? this[string key] => Properties.TryGetValue(key, out var value) ? value : null;
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<CapturedLog> Entries { get; } = [];

    public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
        new ScopeCapture();

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var properties = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["State"] = state
            };

        Entries.Add(new CapturedLog(logLevel, eventId, properties, exception, formatter(state, exception)));
    }

    private sealed class ScopeCapture : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
