using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StellarisAIBridge.Infrastructure.Configuration;

namespace StellarisAIBridge.Infrastructure.Logging;

/// <summary>Asynchronous local log sink. It deliberately owns no console and redacts credential-shaped fragments.</summary>
public sealed class BridgeFileLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    private const int QueueCapacity = 2048;
    private const long MaxLogBytes = 10L * 1024 * 1024;
    private readonly Channel<string> _entries = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _writer;
    private readonly string _path;

    public BridgeFileLoggerProvider(RuntimePaths paths)
    {
        Directory.CreateDirectory(paths.Root);
        _path = paths.LogPath;
        _writer = WriteAsync();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _entries.Writer);

    public void Dispose()
    {
        _entries.Writer.TryComplete();
        try { _writer.GetAwaiter().GetResult(); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _entries.Writer.TryComplete();
        try { await _writer.ConfigureAwait(false); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private async Task WriteAsync()
    {
        await foreach (var entry in _entries.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length >= MaxLogBytes) File.Move(_path, _path + ".1", true);
                await File.AppendAllTextAsync(_path, entry + Environment.NewLine).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class FileLogger(string category, ChannelWriter<string> writer) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = Redact(formatter(state, exception));
            if (exception is not null) message += $" | {exception.GetType().Name}: {Redact(exception.Message)}";
            writer.TryWrite($"{DateTimeOffset.UtcNow:O} [{logLevel}] {category}: {message}");
        }

        private static string Redact(string value)
        {
            var redacted = System.Text.RegularExpressions.Regex.Replace(value, "(?i)([\\\"']?(?:authorization|api[_-]?key|password|secret)[\\\"']?\\s*[:=]\\s*[\\\"']?)[^\\\"'\\s,;}]+[\\\"']?", "$1<redacted>");
            return System.Text.RegularExpressions.Regex.Replace(redacted, "(?i)\\bBearer\\s+[^\\s,;]+", "Bearer <redacted>");
        }
    }
}
