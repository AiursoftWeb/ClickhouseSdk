using Microsoft.Extensions.Logging;

namespace Aiursoft.ClickhouseLoggerProvider;

/// <summary>
/// A logger that captures messages and stores them in a ClickHouse buffer.
/// </summary>
public class ClickhouseLogger : ILogger
{
    private readonly string _categoryName;
    private readonly LoggingDbContext _dbContext;
    private readonly Action<Exception>? _onExceptionLogged;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClickhouseLogger"/> class.
    /// </summary>
    public ClickhouseLogger(string categoryName, LoggingDbContext dbContext)
        : this(categoryName, dbContext, null)
    {
    }

    internal ClickhouseLogger(string categoryName, LoggingDbContext dbContext, Action<Exception>? onExceptionLogged)
    {
        _categoryName = categoryName;
        _dbContext = dbContext;
        _onExceptionLogged = onExceptionLogged;
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => _dbContext.Enabled;

    /// <inheritdoc />
    public void Log<TState>(
        LogLevel logLevel, 
        EventId eventId, 
        TState state, 
        Exception? exception, 
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        if (exception != null)
        {
            _onExceptionLogged?.Invoke(exception);
        }

        var entry = new LogEntry
        {
            Category = _categoryName,
            LogLevel = (int)logLevel,
            Message = formatter(state, exception),
            Exception = exception?.ToString() ?? string.Empty,
            EventTime = DateTime.UtcNow
        };

        _dbContext.Logs.Add(entry);
    }
}
