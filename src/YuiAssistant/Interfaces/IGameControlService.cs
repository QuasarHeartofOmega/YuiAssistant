using System;
using System.Threading;
using System.Threading.Tasks;
using YuiAssistant.Models;

namespace YuiAssistant.Interfaces;

public interface IGameControlService : IDisposable
{
    /// <summary>
    /// Запуск HTTP/WebSocket слушателя для приема Structured Spatial Vision от мода Minecraft.
    /// </summary>
    Task StartListeningAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Отправка команды действия обратно в мод.
    /// </summary>
    Task SendActionAsync(GameActionDto action, CancellationToken cancellationToken);

    /// <summary>
    /// Событие получения нового состояния зрения от игры.
    /// </summary>
    event Action<GameVisionDto> OnVisionReceived;

    /// <summary>
    /// Событие получения компактного состояния игры.
    /// </summary>
    event Action<SmartStateDto> OnStateReceived;
}