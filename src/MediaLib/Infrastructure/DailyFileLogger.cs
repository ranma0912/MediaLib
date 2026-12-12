using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace MediaLib.Infrastructure;

/// <summary>
/// 日志文本脱敏：把异常堆栈中的“in &lt;绝对路径&gt;:line N”改为“in &lt;文件名&gt;:line N”，
/// 避免把本机源代码路径泄露到日志或控制台。
/// </summary>
public static class LogSanitizer
{
    private static readonly Regex SourcePathRegex = new(@" in (?<loc>.+?):line (?<line>\d+)", RegexOptions.Compiled);

    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return SourcePathRegex.Replace(text, m =>
        {
            var loc = m.Groups["loc"].Value;
            var name = loc;
            var idx = loc.LastIndexOfAny(new[] { '\\', '/' });
            if (idx >= 0 && idx < loc.Length - 1) name = loc[(idx + 1)..];
            return $" in {name}:line {m.Groups["line"].Value}";
        });
    }
}

/// <summary>
/// 将服务运行日志写入独立的 .log 文本文件，按自然日自动分割（medialib-yyyyMMdd.log）。
/// 不依赖第三方日志库；日志写入失败不会影响主流程。
/// </summary>
public sealed class DailyFileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly object _gate = new();
    private StreamWriter _writer;
    private DateOnly _currentDate;
    private bool _disposed;

    public DailyFileLoggerProvider(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public ILogger CreateLogger(string categoryName) => new DailyFileLogger(this, categoryName);

    internal void Write(LogLevel level, string category, string message, Exception exception)
    {
        if (_disposed) return;
        try
        {
            var now = DateTime.Now;
            var date = DateOnly.FromDateTime(now);
            lock (_gate)
            {
                if (_disposed) return;
                if (_writer is null || date != _currentDate)
                    OpenNewFile(date);

                _writer.WriteLine($"{now:yyyy-MM-dd HH:mm:ss.fff} [{ShortLevel(level)}] [{category}] {LogSanitizer.Sanitize(message)}");
                if (exception is not null)
                {
                    _writer.WriteLine($"    {exception.GetType().Name}: {LogSanitizer.Sanitize(exception.Message)}");
                    _writer.WriteLine(LogSanitizer.Sanitize(exception.StackTrace));
                }
                _writer.Flush();
            }
        }
        catch
        {
            // 日志写入失败不得影响业务运行
        }
    }

    private void OpenNewFile(DateOnly date)
    {
        _writer?.Dispose();
        var path = Path.Combine(_directory, $"medialib-{date:yyyyMMdd}.log");
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
        _currentDate = date;
    }

    private static string ShortLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "LOG"
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }

    private sealed class DailyFileLogger(DailyFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) where TState : notnull
        {
            if (!IsEnabled(logLevel)) return;
            string message;
            try { message = formatter(state, exception); }
            catch (Exception ex) { message = $"[格式化日志失败] {ex.Message}"; }
            provider.Write(logLevel, category, message, exception);
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}

public sealed class SafeConsoleFormatterOptions : ConsoleFormatterOptions { }

/// <summary>
/// 控制台日志格式化器：格式接近默认 simple，但异常堆栈中的源代码路径会被脱敏。
/// </summary>
public sealed class SafeConsoleFormatter : ConsoleFormatter
{
    public SafeConsoleFormatter() : base("safe") { }

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null) return;
        var level = logEntry.LogLevel switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            LogLevel.Critical => "crit",
            _ => "log "
        };
        var id = logEntry.EventId.Id == 0 ? "" : $"[{logEntry.EventId.Id}]";
        textWriter.WriteLine($"{level}: {logEntry.Category}{id}");
        textWriter.WriteLine($"      {LogSanitizer.Sanitize(message)}");
        if (logEntry.Exception is not null)
            textWriter.Write(LogSanitizer.Sanitize(logEntry.Exception.ToString()));
    }
}
