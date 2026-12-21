using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using LLama.Sampling; // <-- Правильный namespace для DefaultSamplingPipeline
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;
using YuiAssistant.Core.Context;
using YuiAssistant.Core.Hardware;

namespace YuiAssistant.Core.Brain;

public class GameBrainService : IGameBrainService
{
    private const string SystemPrompt =
        "Ты - модуль управления персонажем Minecraft. " +
        "Отвечай ТОЛЬКО валидным JSON, без markdown, без пояснений, без тега think. " +
        "Формат: {\"action\":\"Mine\",\"target\":{\"x\":0,\"y\":0,\"z\":0}," +
        "\"duration_ms\":500,\"reasoning\":\"кратко на русском\"}. " +
        "Допустимые action: Move, Mine, Place, Craft, Attack, UseItem, Wait. " +
        "Если данных недостаточно или цель недоступна - используй Wait.";

    private readonly AppSettings _settings;
    private readonly IHardwareDetectionService _hardware;
    private readonly ILogger<GameBrainService> _logger;
    private readonly ContextBus _bus;

    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _inferGate = new(1, 1);
    private readonly object _ctsLock = new();

    private LLamaWeights? _weights;
    private LLamaContext? _context;
    private InteractiveExecutor? _executor;
    private CancellationTokenSource? _activeInference;

    private bool _isInitialized;
    private bool _isPoisoned;
    private bool _pendingSoftRestart;
    private readonly BrainHealth _health = new();

    /// <summary>P0.4: готовность мозга к решению.</summary>
    public bool IsHealthy => _isInitialized && !_isPoisoned && !_health.IsPoisoned && !_pendingSoftRestart;
    private bool _supportsThinkingToggle;

    public double CurrentTokensPerSecond { get; private set; }

    public GameBrainService(IOptions<AppSettings> settings, IHardwareDetectionService hardware, ContextBus bus, ILogger<GameBrainService> logger)
    {
        _settings = settings.Value;
        _hardware = hardware;
        _bus = bus;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isInitialized && !_isPoisoned)
                return;

            ReleaseCore();

            // Планировщик нагрузки: бюджет VRAM/RAM (70/30–50/50) + бэкенд CUDA/Vulkan/CPU.
            var plan = _hardware.PlanModelLoad(
                _settings.Llm.GameModelPath, _settings.Llm.ContextSize, _settings.Llm.BatchSize);
            if (plan.Note != null)
                _logger.LogInformation("GameBrain load plan: {Note}", plan.Note);

            var (weights, context, _) = LlmLoadHelper.LoadWithRetries(
                _settings.Llm.GameModelPath, plan, _settings, _logger, "GameBrain");
            _weights = weights;
            _context = context;
            _executor = new InteractiveExecutor(_context);

            // PLAN.md п.1: маркеры thinking — только для моделей, которые их понимают.
            var gguf = GgufInspector.TryInspect(_settings.Llm.GameModelPath);
            _supportsThinkingToggle = ThinkingPolicy.SupportsThinkingToggle(gguf?.Architecture);

            _isPoisoned = false;
            _pendingSoftRestart = false;
            _isInitialized = true;
            _health.MarkRecovered();

            _logger.LogInformation("GameBrain initialized.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка инициализации GameBrain");
            ReleaseCore();
            throw;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task<GameActionDto?> DecideActionAsync(
        GameVisionDto vision,
        SmartStateDto state,
        string currentGoal,
        CancellationToken cancellationToken)
    {
        // P0.4 п.1: больной контекст лечится сам, а не бросает «поврежден» навсегда.
        if (!_isInitialized || _isPoisoned || _health.IsPoisoned || _pendingSoftRestart)
            await SoftRestartAsync(cancellationToken).ConfigureAwait(false);

        await _inferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linked = null;

        try
        {
            if (!_isInitialized || _executor == null)
                throw new InvalidOperationException("GameBrain не инициализирован.");

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            lock (_ctsLock)
            {
                _activeInference = linked;
            }

            // P0.3 п.4: цель приходит из шины (её меняет голос), а не из статичного конфига.
            var effectiveGoal = string.IsNullOrWhiteSpace(_bus.CurrentGoal) ? currentGoal : _bus.CurrentGoal;
            if (_bus.IsPaused)
            {
                _logger.LogInformation("GameBrain: игра на паузе по команде пользователя — решение не генерируется");
                return null;
            }

            // P0.3: свежесть зрения и последние события агента уходят в промпт явно.
            string payload = JsonSerializer.Serialize(new
            {
                vision,
                state,
                currentGoal = effectiveGoal,
                context = _bus.BuildGameExtras(_settings.Game.VisionTtlMs)
            });

            // P0.4 п.1: кривой JSON — ошибка вывода, а не порча контекста: 1–2 retry без poison.
            for (var attempt = 0; ; attempt++)
            {
            var systemPrompt = ThinkingPolicy.ApplyToSystemPrompt(SystemPrompt, _settings.Llm.EnableThinking, _supportsThinkingToggle);
            string fullPrompt =
                $"<|im_start|>system\n{systemPrompt}<|im_end|>\n" +
                $"<|im_start|>user\n{payload}<|im_end|>\n" +
                "<|im_start|>assistant";

            var inferenceParams = new InferenceParams
            {
                MaxTokens = 256,
                // P0.2 п.9: ранний стоп по пустой строке — JSON-объект уже закончен,
                // хвост «пояснений» не генерируется (экономит токены и время решения).
                AntiPrompts = LlmTuningPolicy.JsonAntiPrompts(_settings.Llm.StopSequences),
                SamplingPipeline = new DefaultSamplingPipeline // <-- Исправленный namespace
                {
                    Temperature = 0.2f // Низкая температура для детерминированного JSON
                }
            };

            var sb = new StringBuilder();
            // P0.2 п.9: prompt eval и generation измеряются раздельно.
            var speed = new InferenceSpeed();

            await foreach (var token in _executor
                .InferAsync(fullPrompt, inferenceParams, linked.Token)
                .ConfigureAwait(false))
            {
                sb.Append(token);
                speed.OnToken();
            }

            var m = speed.Finish();
            CurrentTokensPerSecond = m.GenerationTokensPerSecond;
            _logger.LogInformation(
                "GameBrain решение за {Seconds:F2}с (prompt_eval={PromptMs:F0}мс, generation={GenTps:F1} ток/с, tokens={Tokens})",
                m.TotalSeconds, m.PromptEvalMs, m.GenerationTokensPerSecond, m.Tokens);

            // Вырезаем раздумья до поиска JSON (в <think> могут быть фигурные скобки).
            string clean = ThinkingPolicy.StripThinking(sb.ToString()).Trim();
            int first = clean.IndexOf('{');
            int last = clean.LastIndexOf('}');

            if (first < 0 || last <= first)
            {
                if (attempt < BrainHealth.MaxOutputRetries)
                {
                    _logger.LogWarning("GameBrain: в ответе нет JSON — retry {Attempt}/{Max}", attempt + 1, BrainHealth.MaxOutputRetries);
                    continue;
                }
                throw new JsonException("В ответе модели нет JSON-объекта.");
            }

            clean = clean.Substring(first, last - first + 1);

            try
            {
                var action = JsonSerializer.Deserialize<GameActionDto>(clean,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                _health.RegisterSuccess();
                if (action != null) _bus.NoteEvent($"решение: {action.Action}");
                return action;
            }
            catch (JsonException) when (attempt < BrainHealth.MaxOutputRetries)
            {
                _logger.LogWarning("GameBrain: невалидный JSON — retry {Attempt}/{Max}", attempt + 1, BrainHealth.MaxOutputRetries);
            }
            }
        }
        catch (OperationCanceledException)
        {
            // P0.4 п.2: отмена свопа/голоса — не ошибка модели и не Error в логе.
            _logger.LogDebug("GameBrain: решение отменено (своп/голос)");
            return new GameActionDto { Action = ActionType.Wait, Reasoning = "Отменено" };
        }
        catch (JsonException ex)
        {
            var d = _health.Register(ex);
            _pendingSoftRestart = d.SoftRestart;
            _logger.LogWarning("GameBrain: вывод невалиден ({Reason}, серия {Streak}) — игра продолжается", d.Reason, _health.OutputStreak);
            if (d.Escalate) Escalate("модель 5 раз подряд выдала невалидный вывод");
            return new GameActionDto { Action = ActionType.Wait, Reasoning = "Повтор решения" };
        }
        catch (Exception ex)
        {
            var d = _health.Register(ex);
            _isPoisoned = d.HardRestart;
            _pendingSoftRestart = d.SoftRestart;
            _logger.LogError(ex, "Ошибка решения GameBrain ({Kind}, soft={Soft}, hard={Hard})", d.Kind, d.SoftRestart, d.HardRestart);
            if (d.Escalate) Escalate("нативные сбои модели подряд");
            return new GameActionDto { Action = ActionType.Wait, Reasoning = "Ошибка модели" };
        }
        finally
        {
            lock (_ctsLock)
            {
                _activeInference = null;
            }

            linked?.Dispose();
            _inferGate.Release();
        }
    }

    /// <summary>
    /// P1.1: решение по контракту v2 — сцена словами + каталог навыков + результаты прошлых
    /// действий. Модель выбирает НАВЫК с параметрами, детерминированная логика живёт в моде.
    /// </summary>
    public async Task<SkillActionDto?> DecideSkillAsync(
        SmartStateV2Dto state, GameVisionV2Dto? vision, string currentGoal, CancellationToken cancellationToken)
    {
        if (!_isInitialized || _isPoisoned || _health.IsPoisoned || _pendingSoftRestart)
            await SoftRestartAsync(cancellationToken).ConfigureAwait(false);
        if (_bus.IsPaused) return null;

        var scene = Core.Game.SceneNarrator.Describe(state, vision, _bus.Catalog);
        var goal = string.IsNullOrWhiteSpace(_bus.CurrentGoal) ? currentGoal : _bus.CurrentGoal;
        // P1.3: узел прогрессии + память мира + последние решения — агент помнит, что пробовал.
        var plannerContext = _bus.Planner.BuildContext(state.Position, goal,
            key => state.Inventory.Any(i => i.Name.Contains(key, StringComparison.OrdinalIgnoreCase) ||
                                            i.Id.ToString() == key),
            _bus.CompletedNodes);
        var payload = scene + "\nЦель: " + goal + "\n" + plannerContext + "\n" + _bus.Catalog.BuildLegend() + "\n" +
                      _bus.BuildResultsContext() + "\nОтветь СТРОГО одним JSON: {\"skill\":\"...\",\"params\":{},\"reasoning\":\"...\"}";

        await _inferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linked = null;
        try
        {
            if (_executor == null) throw new InvalidOperationException("GameBrain не инициализирован.");
            var systemPrompt = ThinkingPolicy.ApplyToSystemPrompt(SystemPrompt, _settings.Llm.EnableThinking, _supportsThinkingToggle);
            var fullPrompt = $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\n{payload}<|im_end|>\n<|im_start|>assistant";
            var inferenceParams = new InferenceParams
            {
                Temperature = 0.2f,
                MaxTokens = 192,
                AntiPrompts = LlmTuningPolicy.JsonAntiPrompts(_settings.Llm.StopSequences)
            };

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_ctsLock) { _activeInference = linked; }

            var sb = new StringBuilder();
            var speed = new InferenceSpeed();
            await foreach (var token in _executor.InferAsync(fullPrompt, inferenceParams, linked.Token).ConfigureAwait(false))
            {
                sb.Append(token);
                speed.OnToken();
            }
            var m = speed.Finish();
            CurrentTokensPerSecond = m.GenerationTokensPerSecond;

            var clean = ThinkingPolicy.StripThinking(sb.ToString());
            var first = clean.IndexOf('{');
            var last = clean.LastIndexOf('}');
            if (first < 0 || last <= first)
            {
                _health.Register(new JsonException("no-json"));
                _logger.LogWarning("GameBrain v2: в ответе нет JSON — навык не выбран");
                return null;
            }

            var action = JsonSerializer.Deserialize<SkillActionDto>(clean.Substring(first, last - first + 1),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (action == null) return null;

            if (!_bus.Catalog.Validate(action, out var reason))
            {
                _health.Register(new JsonException(reason));
                _logger.LogWarning("GameBrain v2: навык отклонён каталогом ({Reason})", reason);
                return null;
            }

            _health.RegisterSuccess();
            if (string.IsNullOrWhiteSpace(action.Id))
                action.Id = "a-" + Guid.NewGuid().ToString("N")[..8];
            _bus.NoteSkillIssued(action.Id, action.Skill, action.Reasoning);
            _bus.NoteEvent($"навык: {action.Skill}");
            _logger.LogInformation("GameBrain v2: {Skill} за {Seconds:F2}с (prompt_eval={Prompt:F0}мс)",
                action.Skill, m.TotalSeconds, m.PromptEvalMs);
            return action;
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("GameBrain v2: решение отменено");
            return null;
        }
        catch (Exception ex)
        {
            var d = _health.Register(ex);
            _isPoisoned = d.HardRestart;
            _pendingSoftRestart = d.SoftRestart;
            _logger.LogError(ex, "GameBrain v2: ошибка решения ({Kind})", d.Kind);
            if (d.Escalate) Escalate("нативные сбои модели подряд");
            return null;
        }
        finally
        {
            lock (_ctsLock) { _activeInference = null; }
            linked?.Dispose();
            _inferGate.Release();
        }
    }

    /// <summary>P0.4: серия неудач → пауза игры + событие для голосового уведомления.</summary>
    private void Escalate(string reason)
    {
        _bus.Pause(reason);
        _bus.NoteEvent("ИГРА НА ПАУЗЕ: " + reason + " — нужно вмешательство пользователя");
        _logger.LogError("GameBrain: эскалация — {Reason}", reason);
    }

    /// <summary>
    /// P0.4 п.4: soft-перезапуск — контекст пересоздаётся от тех же весов; цель, пауза и
    /// память мира живут в шине и переживают перезапуск по построению.
    /// </summary>
    public async Task SoftRestartAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_weights != null)
            {
                lock (_ctsLock) { try { _activeInference?.Cancel(); } catch { } }
                if (await _inferGate.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        try { _context?.Dispose(); } catch { }
                        _context = _weights.CreateContext(new ModelParams(_settings.Llm.GameModelPath)
                        {
                            ContextSize = (uint)Math.Max(1024, _settings.Llm.ContextSize),
                            BatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize),
                            UBatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize)
                        });
                        _executor = new InteractiveExecutor(_context);
                        _isPoisoned = false;
                        _pendingSoftRestart = false;
                        _isInitialized = true;
                        _health.MarkRecovered();
                        _logger.LogInformation("GameBrain: soft-перезапуск выполнен (цель и память сохранены)");
                        return;
                    }
                    finally { _inferGate.Release(); }
                }
            }
            ReleaseCore();
        }
        finally { _stateGate.Release(); }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UnloadAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_ctsLock)
            {
                _activeInference?.Cancel();
            }

            if (!await _inferGate.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false))
            {
                throw new InvalidOperationException("GameBrain занят, выгрузка отложена.");
            }

            try
            {
                ReleaseCore();
                _logger.LogInformation("GameBrain unloaded.");
            }
            finally
            {
                _inferGate.Release();
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private void ReleaseCore()
    {
        lock (_ctsLock)
        {
            try { _activeInference?.Cancel(); }
            catch (ObjectDisposedException) { }
            _activeInference?.Dispose();
            _activeInference = null;
        }

        _executor = null;

        try { _context?.Dispose(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Ошибка освобождения контекста GameBrain."); }

        try { _weights?.Dispose(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Ошибка освобождения весов GameBrain."); }

        _context = null;
        _weights = null;
        _isInitialized = false;
        _isPoisoned = false;
    }

    public void Dispose()
    {
        try
        {
            if (_inferGate.Wait(TimeSpan.FromSeconds(5)))
            {
                try { ReleaseCore(); }
                finally { _inferGate.Release(); }
            }
            else
            {
                ReleaseCore();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ошибка Dispose GameBrain.");
        }

        _stateGate.Dispose();
        _inferGate.Dispose();
    }
}
