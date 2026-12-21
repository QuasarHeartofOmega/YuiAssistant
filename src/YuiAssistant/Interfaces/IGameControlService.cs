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

    /// <summary>P1.1: токен X-Yui-Token, который мод обязан присылать на /v2/*.</summary>
    string AuthToken { get; }

    /// <summary>P1.1: расширенное состояние/зрение/события мода (контракт v2).</summary>
    event Action<SmartStateV2Dto>? OnStateV2Received;
    event Action<GameVisionV2Dto>? OnVisionV2Received;
    event Action<GameEventDto>? OnModEvent;

    /// <summary>P1.1: постановка навыка в очередь выдачи моду (/v2/actions).</summary>
    Task SendSkillAsync(SkillActionDto action, CancellationToken cancellationToken);
}
