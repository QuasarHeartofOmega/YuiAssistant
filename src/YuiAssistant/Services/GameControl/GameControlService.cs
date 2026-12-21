using System;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Core.Context;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Services.GameControl;

public class GameControlService : IGameControlService
{
    private readonly AppSettings _settings;
    private readonly ILogger<GameControlService> _logger;
    private readonly ContextBus _bus;
    private HttpListener? _listener;
    // P0.4 п.3: очередь с id/TTL вместо одиночного слота (команды больше не теряются молча).
    private readonly ActionQueue _actions;
    private readonly object _actionLock = new();

    public event Action<GameVisionDto>? OnVisionReceived;
    public event Action<SmartStateDto>? OnStateReceived;

    public GameControlService(IOptions<AppSettings> settings, ContextBus bus, ILogger<GameControlService> logger)
    {
        _settings = settings.Value;
        _actions = new ActionQueue(16, settings.Value.Game.DecisionTtlMs);
        _bus = bus;
        _logger = logger;
    }

    public async Task StartListeningAsync(CancellationToken cancellationToken)
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_settings.Game.HttpPort}/");
        _listener.Start();
        _logger.LogInformation("GameControl HTTP listener started on port {Port}", _settings.Game.HttpPort);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(context, cancellationToken), cancellationToken);
            }
            catch (HttpListenerException)
            {
                break; // Listener закрыт
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in GameControl listener loop");
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/vision")
            {
                var body = await ReadBodyAsync(request, ct);
                var vision = JsonSerializer.Deserialize<GameVisionDto>(body);
                if (vision != null)
                {
                    _bus.NoteVision();
                    OnVisionReceived?.Invoke(vision);
                    response.StatusCode = 200;
                }
            }
            else if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/state")
            {
                var body = await ReadBodyAsync(request, ct);
                var state = JsonSerializer.Deserialize<SmartStateDto>(body);
                if (state != null)
                {
                    // P0.3: первый /state = старт игровой сессии → переоценка резидентности.
                    if (_bus.NoteGameSession())
                        _logger.LogInformation("GameControl: игровая сессия начата (первый /state)");
                    OnStateReceived?.Invoke(state);
                    response.StatusCode = 200;
                }
            }
            else if (request.HttpMethod == "GET" && request.Url?.AbsolutePath == "/action")
            {
                GameActionDto? actionToReturn;
                lock (_actionLock)
                {
                    actionToReturn = _actions.Dequeue()?.Action;
                }

                if (actionToReturn != null)
                {
                    response.ContentType = "application/json";
                    var json = JsonSerializer.Serialize(actionToReturn);
                    var buffer = Encoding.UTF8.GetBytes(json);
                    response.ContentLength64 = buffer.Length;
                    await response.OutputStream.WriteAsync(buffer, 0, buffer.Length, ct);
                    response.StatusCode = 200;
                }
                else
                {
                    // Возвращаем действие "Wait" по умолчанию, если нового нет
                    var defaultAction = new GameActionDto { Action = ActionType.Wait, Reasoning = "No new command" };
                    response.ContentType = "application/json";
                    var json = JsonSerializer.Serialize(defaultAction);
                    var buffer = Encoding.UTF8.GetBytes(json);
                    response.ContentLength64 = buffer.Length;
                    await response.OutputStream.WriteAsync(buffer, 0, buffer.Length, ct);
                    response.StatusCode = 200;
                }
            }
            else
            {
                response.StatusCode = 404;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling game request");
            response.StatusCode = 500;
        }
        finally
        {
            response.Close();
        }
    }

    private async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        using var reader = new System.IO.StreamReader(request.InputStream, request.ContentEncoding);
        return await reader.ReadToEndAsync(ct);
    }

    public Task SendActionAsync(GameActionDto action, CancellationToken cancellationToken)
    {
        lock (_actionLock)
        {
            _actions.Enqueue(action);
        }
        _logger.LogDebug("Action queued for Minecraft: {Action}", action.Action);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _listener?.Stop();
        _listener?.Close();
    }
}