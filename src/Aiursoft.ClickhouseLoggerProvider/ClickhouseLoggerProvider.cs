using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Aiursoft.ClickhouseLoggerProvider;

/// <summary>
/// A provider for creating <see cref="ClickhouseLogger"/> instances.
/// Manages a background task to periodically flush logs to ClickHouse.
/// </summary>
public sealed class ClickhouseLoggerProvider : ILoggerProvider
{
    private static readonly TimeSpan FinalFlushTimeout = TimeSpan.FromSeconds(3);
    private readonly LoggingDbContext _dbContext;
    private readonly ConcurrentDictionary<string, ClickhouseLogger> _loggers = new();
    private readonly CancellationTokenSource _cts = new();
    private Exception? _lastLoggedException;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClickhouseLoggerProvider"/> class.
    /// </summary>
    /// <param name="dbContext">The database context used for log storage.</param>
    public ClickhouseLoggerProvider(LoggingDbContext dbContext)
    {
        _dbContext = dbContext;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        // Start background flushing
        Task.Run(BackgroundFlush);
    }

    private async Task BackgroundFlush()
    {
        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, _cts.Token);
                await _dbContext.SaveChangesAsync();
            }
            catch (OperationCanceledException)
            {
                // Task is being cancelled, ignore
            }
            catch (Exception e)
            {
                // Fail-safe to avoid crashing the background worker
                Console.Error.WriteLine($"Failed to flush logs to Clickhouse: {e.Message}");
            }
        }
    }

    private void RecordLoggedException(Exception exception)
    {
        Volatile.Write(ref _lastLoggedException, exception);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        HandleUnhandledException(e.ExceptionObject, e.IsTerminating);
    }

    internal void HandleUnhandledException(object? exceptionObject, bool isTerminating)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_dbContext.Enabled)
        {
            return;
        }

        if (exceptionObject is Exception ex &&
            !ReferenceEquals(ex, Volatile.Read(ref _lastLoggedException)))
        {
            _dbContext.Logs.Add(new LogEntry
            {
                Category = "AppDomain.UnhandledException",
                LogLevel = (int)LogLevel.Critical,
                Message = $"Unhandled exception (IsTerminating={isTerminating}): {ex.Message}",
                Exception = ex.ToString(),
                EventTime = DateTime.UtcNow
            });
        }

        FlushBestEffort();
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        FlushBestEffort();
    }

    private void FlushBestEffort()
    {
        if (!_dbContext.Enabled)
        {
            return;
        }

        try
        {
            _dbContext.SaveChangesAsync().Wait(FinalFlushTimeout);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Failed to flush logs to Clickhouse: {e.Message}");
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, name => new ClickhouseLogger(name, _dbContext, RecordLoggedException));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _cts.Cancel();
        // Final attempt to flush logs before disposal without masking original exceptions
        FlushBestEffort();
        _dbContext.Dispose();
        _cts.Dispose();
    }
}
