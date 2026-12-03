using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace TwitchMiner.Logging;

/// <summary>
/// Writes log lines to {dir}/miner-YYYY-MM-DD.log (one file per day, UTF-8) from a background task.
/// Files older than <c>retentionDays</c> are deleted.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly int _retentionDays;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly Task _writer;

    public FileLoggerProvider(string dir, int retentionDays = 14)
    {
        _dir = dir;
        _retentionDays = retentionDays;
        Directory.CreateDirectory(dir);
        _writer = Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName)
    {
        var (account, category) = Accounts.AccountTags.Split(categoryName);
        return new FileLogger(this, account, ShortCategory(category));
    }

    internal void Enqueue(string line) => _queue.Writer.TryWrite(line);

    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        var day = DateOnly.MinValue;
        try
        {
            await foreach (var line in _queue.Reader.ReadAllAsync())
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                if (writer is null || today != day)
                {
                    if (writer is not null)
                        await writer.DisposeAsync();
                    day = today;
                    var path = Path.Combine(_dir, $"miner-{day:yyyy-MM-dd}.log");
                    writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
                    DeleteOldFiles();
                }
                await writer.WriteLineAsync(line);
                // Flush once the burst is written. (Reader.Count throws on a single-reader channel,
                // which silently killed this loop after the first line.)
                if (!_queue.Reader.TryPeek(out _))
                    await writer.FlushAsync();
            }
        }
        catch (Exception ex)
        {
            // Logging must never take the miner down
            Console.Error.WriteLine($"File log stopped: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (writer is not null)
                await writer.DisposeAsync();
        }
    }

    private void DeleteOldFiles()
    {
        var cutoff = DateTime.Now.AddDays(-_retentionDays);
        foreach (var file in Directory.EnumerateFiles(_dir, "miner-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
            catch (IOException) { }
        }
    }

    private static string ShortCategory(string category)
    {
        var dot = category.LastIndexOf('.');
        return dot >= 0 ? category[(dot + 1)..] : category;
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(3));
    }

    private sealed class FileLogger(FileLoggerProvider provider, string? account, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            var level = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                _ => "CRT",
            };
            var who = Accounts.AccountTags.Multiple && Accounts.AccountTags.Get(account) is { } tag ? $"[{tag.Label}] " : "";
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {who}{category}: {formatter(state, exception)}";
            if (exception is not null)
                line += Environment.NewLine + exception;
            provider.Enqueue(line);
        }
    }
}
