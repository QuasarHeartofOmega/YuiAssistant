using System;
using System.IO;
using Microsoft.Extensions.Logging;

namespace YuiAssistant.Core.Logging;

/// <summary>
/// Кастомный провайдер логгера, который записывает логи в новый файл для каждой сессии.
/// Формат имени файла: log_YYYY-MM-DD_HH-mm-ss.txt
/// </summary>
public class CustomFileLoggerProvider : ILoggerProvider, ISessionLogger
{
    private readonly string _logDirectory;
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    public string CurrentLogFilePath { get; }
    public event Action<string>? OnLogWritten;

    public CustomFileLoggerProvider(string logDirectory)
    {
        _logDirectory = logDirectory;
        Directory.CreateDirectory(_logDirectory);

        // Новый файл для каждой сессии
        CurrentLogFilePath = Path.Combine(_logDirectory, $"log_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");

        // FileShare.Read позволяет читать файл параллельно (например, из UI или другого процесса)
        var fileStream = new FileStream(CurrentLogFilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(fileStream) { AutoFlush = true };

        WriteInternal("INFO", "System", $"--- Новая сессия начата. Лог записывается в: {CurrentLogFilePath} ---");
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new CustomFileLogger(categoryName, this);
    }

    internal void WriteInternal(string level, string category, string message)
    {
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var logLine = $"[{timestamp}] [{level,-5}] [{category}] {message}";

        lock (_lock)
        {
            try
            {
                _writer.WriteLine(logLine);
            }
            catch
            {
                // Игнорируем ошибки записи, чтобы не обрушить приложение
            }
        }

        try
        {
            OnLogWritten?.Invoke(logLine);
        }
        catch
        {
            // Игнорируем ошибки подписчиков
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                WriteInternal("INFO", "System", "--- Сессия завершена ---");
                _writer.Dispose();
            }
            catch
            {
                // Игнорируем
            }
        }
    }

    private class CustomFileLogger : ILogger
    {
        private readonly string _categoryName;
        private readonly CustomFileLoggerProvider _provider;

        public CustomFileLogger(string categoryName, CustomFileLoggerProvider provider)
        {
            _categoryName = categoryName;
            _provider = provider;
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var message = formatter(state, exception);
            if (exception != null)
            {
                message += $"\n[Exception] {exception.GetType().Name}: {exception.Message}\n{exception.StackTrace}";
            }

            _provider.WriteInternal(logLevel.ToString().ToUpper(), _categoryName, message);
        }
    }

    private class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose() { }
    }
}