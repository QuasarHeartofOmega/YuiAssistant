using System;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Core.Context;
using YuiAssistant.Core.Game;
using YuiAssistant.Core.GameControl;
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

    private readonly SkillQueue _skills = new();

    /// <summary>P1.1: токен мода (из конфига или сгенерирован при старте).</summary>
    private readonly bool _verbose;
    public string AuthToken { get; }

    public event Action<SmartStateV2Dto>? OnStateV2Received;
    public event Action<GameVisionV2Dto>? OnVisionV2Received;
    public event Action<GameEventDto>? OnModEvent;

    public event Action<GameVisionDto>? OnVisionReceived;
    public event Action<SmartStateDto>? OnStateReceived;

    public GameControlService(IOptions<AppSettings> settings, ContextBus bus, ILogger<GameControlService> logger)
    {
        _settings = settings.Value;
        _actions = new ActionQueue(16, settings.Value.Game.DecisionTtlMs);
        _bus = bus;
        _logger = logger;
        _verbose = _settings.Game.VerboseLog;
        AuthToken = string.IsNullOrWhiteSpace(_settings.Game.AuthToken)
            ? Guid.NewGuid().ToString("N")
            : _settings.Game.AuthToken.Trim();
    }

    public async Task StartListeningAsync(CancellationToken cancellationToken)
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_settings.Game.HttpPort}/");
        _listener.Start();
        if (_verbose) _logger.LogDebug("GameControl: режим verbose-лога включён; /state и /vision пишутся целиком");
        _logger.LogInformation("GameControl HTTP listener started on port {Port}", _settings.Game.HttpPort);
        _logger.LogInformation("MOD-API v2 готов. X-Yui-Token={Token} — пропиши его в конфиге мода", AuthToken);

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
            var path = request.Url?.AbsolutePath ?? string.Empty;

            // P1.1: /v2/* требует токен — иначе любой локальный процесс рулит персонажем.
            if (path.StartsWith("/v2/", StringComparison.OrdinalIgnoreCase))
            {
                var token = request.Headers["X-Yui-Token"];
                if (!string.Equals(token, AuthToken, StringComparison.Ordinal))
                {
                    _logger.LogWarning("MOD-API: запрос {Path} без верного X-Yui-Token отклонён", path);
                    response.StatusCode = 401;
                    return;
                }

                await HandleV2Async(path, request, response, ct);
                return;
            }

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
        catch (RequestTooLargeException ex)
        {
            _logger.LogWarning("MOD-API: {Message}", ex.Message);
            response.StatusCode = 413;
        }
        catch (RequestReadTimeoutException ex)
        {
            _logger.LogWarning("MOD-API: {Message}", ex.Message);
            response.StatusCode = 408;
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

    /// <summary>P1.1: маршруты контракта v2. v1 остаётся рабочим на переходный период.</summary>
    private async Task HandleV2Async(string path, HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var method = request.HttpMethod;
        if (method == "POST" && path == "/v2/hello")
        {
            var hello = JsonSerializer.Deserialize<ModHelloDto>(await ReadBodyAsync(request, ct));
            if (hello != null) _bus.SetModCatalog(hello);
            response.StatusCode = 200;
        }
        else if (method == "POST" && path == "/v2/state")
        {
            var state = JsonSerializer.Deserialize<SmartStateV2Dto>(await ReadBodyAsync(request, ct));
            if (state != null)
            {
                if (_bus.NoteGameSession()) _logger.LogInformation("MOD-API v2: игровая сессия начата");
                OnStateV2Received?.Invoke(state);
            }
            response.StatusCode = 200;
        }
        else if (method == "POST" && path == "/v2/vision")
        {
            var vision = JsonSerializer.Deserialize<GameVisionV2Dto>(await ReadBodyAsync(request, ct));
            if (vision != null)
            {
                _bus.NoteVision();
                OnVisionV2Received?.Invoke(vision);
            }
            response.StatusCode = 200;
        }
        else if (method == "POST" && path == "/v2/event")
        {
            var ev = JsonSerializer.Deserialize<GameEventDto>(await ReadBodyAsync(request, ct));
            if (ev != null)
            {
                _bus.NoteModEvent(ev.Type, string.Join(",", ev.Data.Keys));
                OnModEvent?.Invoke(ev);   // немедленная побудка GameLane вне таймера
            }
            response.StatusCode = 200;
        }
        else if (method == "GET" && path == "/v2/actions")
        {
            var list = _skills.Drain();
            await WriteJsonAsync(response, list, ct);
        }
        else if (method == "POST" && path == "/v2/result")
        {
            var result = JsonSerializer.Deserialize<SkillResultDto>(await ReadBodyAsync(request, ct));
            if (result != null)
            {
                _skills.Complete(result.Id);
                _bus.NoteSkillResult(result.Id, result.Status, result.Reason);
                _logger.LogInformation("MOD-API v2: результат {Id} {Status} {Reason}", result.Id, result.Status, result.Reason);
            }
            response.StatusCode = 200;
        }
        else if (method == "POST" && path == "/v2/control")
        {
            var control = JsonSerializer.Deserialize<ModControlDto>(await ReadBodyAsync(request, ct));
            if (control != null)
            {
                switch (control.Command)
                {
                    case "pause": _bus.Pause("mod-control"); break;
                    case "resume": _bus.Resume("mod-control"); break;
                    case "cancel": _skills.CancelAll(); _bus.NoteEvent("действия отменены по control"); break;
                }
            }
            response.StatusCode = 200;
        }
        else
        {
            response.StatusCode = 404;
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object payload, CancellationToken ct)
    {
        response.ContentType = "application/json";
        var buffer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer, 0, buffer.Length, ct);
        response.StatusCode = 200;
    }

    /// <summary>P1.1: навык в очередь выдачи моду.</summary>
    public Task SendSkillAsync(SkillActionDto action, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(action.Id))
            action.Id = "a-" + Guid.NewGuid().ToString("N")[..8];
        _skills.Enqueue(action);
        _logger.LogDebug("MOD-API v2: навык в очереди {Id} {Skill}", action.Id, action.Skill);
        return Task.CompletedTask;
    }

    private async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        // P1.4 п.4: лимит размера JSON + таймаут чтения тела (защита от гигантского/медленного запроса).
        var maxBytes = _settings.Game.MaxRequestBytes;
        if (request.ContentLength64 > maxBytes)
            throw new RequestTooLargeException(maxBytes);

        var timeoutMs = _settings.Game.RequestReadTimeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await RequestBodyReader.ReadLimitedAsync(request.InputStream, request.ContentEncoding, maxBytes, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RequestReadTimeoutException(timeoutMs);
        }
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