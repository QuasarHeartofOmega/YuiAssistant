using System;

namespace YuiAssistant.Core.Logging;

/// <summary>
/// Интерфейс для работы с логгером сессии.
/// Позволяет получать путь к текущему файлу логов и подписываться на события записи.
/// </summary>
public interface ISessionLogger
{
    /// <summary>
    /// Полный путь к текущему файлу логов сессии.
    /// </summary>
    string CurrentLogFilePath { get; }

    /// <summary>
    /// Событие, вызываемое при записи каждой новой строки лога.
    /// Используется для обновления UI в реальном времени.
    /// </summary>
    event Action<string> OnLogWritten;
}