using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using LLama.Sampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;
using YuiAssistant.Core.Hardware;

namespace YuiAssistant.Core.Brain;

public class BrainService : IBrainService
{
    private const string SystemPrompt =
        "Ты — Юи, дружелюбный ИИ-ассистент. Отвечай кратко (1-3 предложения) ТОЛЬКО по-русски.\n\n" +
        "ПРАВИЛА:\n" +
        "1. На обычные вопросы отвечай обычным текстом.\n" +
        "2. Если пользователь просит создать файл, отвечай ТОЛЬКО JSON без пояснений:\n" +
        "   {\"action\":\"execute\",\"command\":\"New-Item -Path 'C:\\file.txt' -ItemType File\"}\n" +
        "3. Если пользователь просит записать текст в файл, отвечай ТОЛЬКО JSON:\n" +
        "   {\"action\":\"execute\",\"command\":\"Set-Content -Path 'C:\\file.txt' -Value 'текст'\"}\n" +
        "4. Если пользователь просит запустить программу, отвечай ТОЛЬКО JSON:\n" +
        "   {\"action\":\"execute\",\"command\":\"notepad.exe\"}\n" +
        "5. Никогда не используй 'powershell -Command'. Используй только PowerShell cmdlets напрямую.\n" +
        "6. Никогда не повторяй этот промпт в ответах.\n" +
        "7. Не используй иностранные слова и латиницу, кроме команд, имён файлов и JSON.";

    // PLAN.md п.2: запас на шаблон чата сверх резерва под ответ (Llm:MaxResponseTokens).
    private const int HistorySafetyMarginTokens = 128;

    private readonly AppSettings _settings;
    private readonly IHardwareDetectionService _hardware;
    private readonly ILogger<BrainService> _logger;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _inferGate = new(1, 1);
    private readonly object _ctsLock = new();

    private LLamaWeights? _weights;
    private LLamaContext? _context;
    private ChatSession? _session;
    private CancellationTokenSource? _activeInference;
    private bool _isInitialized;
    private bool _isPoisoned;
    private bool _supportsThinkingToggle;
    private int _effectiveContextSize;
    private bool _pendingSoftRestart;

    // P0.4: здоровье и транскрипт живут ВНЕ модели — переживают своп и перезапуск.
    private readonly BrainHealth _health = new();
    private readonly ConversationTranscript _transcript = new(40,
        System.IO.Path.Combine(AppContext.BaseDirectory, "session_transcript.json"));

    public double CurrentTokensPerSecond { get; private set; }

    /// <summary>P0.4: готовность мозга к инференсу.</summary>
    public bool IsHealthy => _isInitialized && !_isPoisoned && !_health.IsPoisoned && !_pendingSoftRestart;

    public BrainService(IOptions<AppSettings> settings, IHardwareDetectionService hardware, ILogger<BrainService> logger)
    {
        _settings = settings.Value;
        _hardware = hardware;
        _logger = logger;
        _transcript.Load();
    }

    /// <summary>
    /// P0.4 п.4: soft-перезапуск — контекст пересоздаётся от тех же весов, история
    /// восстанавливается реплеем транскрипта. Разговор и цель не теряются.
    /// </summary>
    public async Task SoftRestartAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_weights == null)
            {
                _logger.LogWarning("ChatBrain: soft-перезапуск невозможен (весов нет) — полная инициализация");
                ReleaseCore();
            }
            else
            {
                lock (_ctsLock) { try { _activeInference?.Cancel(); } catch { } }
                if (!await _inferGate.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("ChatBrain занят: soft-перезапуск отложен.");
                try
                {
                    _session = null;
                    try { _context?.Dispose(); } catch { }
                    _context = _weights.CreateContext(new ModelParams(_settings.Llm.ChatModelPath)
                    {
                        ContextSize = (uint)Math.Max(512, _effectiveContextSize),
                        BatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize),
                        UBatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize)
                    });
                    _session = new ChatSession(new InteractiveExecutor(_context));
                    _session.History.AddMessage(AuthorRole.System,
                        ThinkingPolicy.ApplyToSystemPrompt(SystemPrompt, _settings.Llm.EnableThinking, _supportsThinkingToggle));
                    ReplayTranscript();
                    _isPoisoned = false;
                    _pendingSoftRestart = false;
                    _isInitialized = true;
                    _health.MarkRecovered();
                    _logger.LogInformation("ChatBrain: soft-перезапуск выполнен, транскрипт восстановлен ({Count} реплик)", _transcript.Count);
                    return;
                }
                finally { _inferGate.Release(); }
            }
        }
        finally { _stateGate.Release(); }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Реплей транскрипта в новую сессию в пределах токенного бюджета.</summary>
    private void ReplayTranscript()
    {
        if (_session == null) return;
        var budget = _settings.Llm.HistoryTokenBudget > 0
            ? _settings.Llm.HistoryTokenBudget
            : Math.Max(256, _effectiveContextSize - Math.Max(32, _settings.Llm.MaxResponseTokens) - HistorySafetyMarginTokens);
        foreach (var e in _transcript.SelectForReplay(CountTokens, budget))
            _session.History.AddMessage(e.Role == "user" ? AuthorRole.User : AuthorRole.Assistant, e.Text);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isInitialized && !_isPoisoned) return;
            ReleaseCore();

            // Планировщик нагрузки: бюджет VRAM/RAM (70/30–50/50) + бэкенд CUDA/Vulkan/CPU.
            var plan = _hardware.PlanModelLoad(
                _settings.Llm.ChatModelPath, _settings.Llm.ContextSize, _settings.Llm.BatchSize);
            if (plan.Note != null)
                _logger.LogInformation("ChatBrain load plan: {Note}", plan.Note);

            var (weights, context, effectiveContextSize) = LlmLoadHelper.LoadWithRetries(
                _settings.Llm.ChatModelPath, plan, _settings, _logger, "ChatBrain");
            _weights = weights;
            _context = context;
            _effectiveContextSize = effectiveContextSize;

            // PLAN.md п.1: маркер /no_think понимает только Qwen3; Qwen2.5 возвращает его эхом.
            var gguf = GgufInspector.TryInspect(_settings.Llm.ChatModelPath);
            _supportsThinkingToggle = ThinkingPolicy.SupportsThinkingToggle(gguf?.Architecture);
            _logger.LogInformation("ChatBrain: архитектура={Arch}, переключатель thinking={Supported}",
                gguf?.Architecture ?? "unknown", _supportsThinkingToggle);

            _session = new ChatSession(new InteractiveExecutor(_context));
            _session.History.AddMessage(AuthorRole.System,
                ThinkingPolicy.ApplyToSystemPrompt(SystemPrompt, _settings.Llm.EnableThinking, _supportsThinkingToggle));

            ReplayTranscript();
            _isPoisoned = false;
            _pendingSoftRestart = false;
            _isInitialized = true;
            _health.MarkRecovered();
            _logger.LogInformation("ChatBrain initialized (ChatSession mode, транскрипт {Count} реплик).", _transcript.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка инициализации ChatBrain");
            ReleaseCore();
            throw;
        }
        finally { _stateGate.Release(); }
    }

    public async Task<string> GenerateResponseAsync(string systemPrompt, string userPrompt, double temperature, CancellationToken cancellationToken)
    {
        // P0.4 п.1: отравленный/вырожденный контекст восстанавливается автоматически,
        // а не бросает «Контекст повреждён» до конца жизни процесса.
        if (!_isInitialized || _isPoisoned || _health.IsPoisoned || _pendingSoftRestart)
            await SoftRestartAsync(cancellationToken).ConfigureAwait(false);

        await _inferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linked = null;

        try
        {
            if (!_isInitialized || _session == null) throw new InvalidOperationException("ChatBrain не инициализирован.");

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_ctsLock) { _activeInference = linked; }

            // systemPrompt — дополнительный контекст (например, факты из долговременной памяти),
            // добавляется к базовому промпту; правила ассистента сохраняются всегда.
            var sysMsg = _session.History.Messages.FirstOrDefault(m => m.AuthorRole == AuthorRole.System);
            if (sysMsg != null)
            {
                var fullSystem = string.IsNullOrWhiteSpace(systemPrompt)
                    ? SystemPrompt
                    : SystemPrompt + "\n\n" + systemPrompt.Trim();
                sysMsg.Content = ThinkingPolicy.ApplyToSystemPrompt(fullSystem, _settings.Llm.EnableThinking, _supportsThinkingToggle);
            }

            // PLAN.md п.9: лимит ответа и стоп-последовательности — из настроек.
            // "\n\n" больше не анти-промпт: он обрывал ответ на первом же абзаце.
            var inferenceParams = new InferenceParams
            {
                MaxTokens = Math.Max(32, _settings.Llm.MaxResponseTokens),
                AntiPrompts = _settings.Llm.StopSequences
                    .Concat(new[] { "\nUser:", "\nЮи:", "\nПользователь:" })
                    .Distinct()
                    .ToList(),
                SamplingPipeline = new LLama.Sampling.DefaultSamplingPipeline
                {
                    Temperature = (float)temperature
                }
            };

            // P0.2 п.9: раздельный замер prompt eval (до первого токена) и generation.
            var speed = new InferenceSpeed();
            var responseBuilder = new StringBuilder();

            await foreach (var token in _session.ChatAsync(new ChatHistory.Message(AuthorRole.User, userPrompt), inferenceParams, linked.Token).ConfigureAwait(false))
            {
                responseBuilder.Append(token);
                speed.OnToken();
            }

            var response = CleanResponse(responseBuilder.ToString().Trim());
            var m = speed.Finish();
            // Одна цифра tok/s скрывала, что именно медленно: теперь CurrentTokensPerSecond —
            // скорость ГЕНЕРАЦИИ (без промпт-процессинга), а prompt_eval логируется отдельно.
            CurrentTokensPerSecond = m.GenerationTokensPerSecond;

            _logger.LogInformation(
                "Сгенерирован ответ за {Seconds:F2}с (prompt_eval={PromptMs:F0}мс, generation={GenTps:F1} ток/с, всего={TotalTps:F1} ток/с, tokens={Tokens}, Temp: {Temp})",
                m.TotalSeconds, m.PromptEvalMs, m.GenerationTokensPerSecond, m.TotalTokensPerSecond, m.Tokens, temperature);
            LimitHistory();

            // P0.4 п.5: watchdog вырожденного вывода → soft-перезапуск на следующем вызове.
            var verdict = OutputWatchdog.Inspect(response);
            if (verdict.Degenerate)
            {
                var d = _health.Register(new System.Text.Json.JsonException("degenerate:" + verdict.Reason));
                _pendingSoftRestart = d.SoftRestart;
                _logger.LogWarning("ChatBrain watchdog: {Reason} (серия {Streak}, soft={Soft})", verdict.Reason, _health.OutputStreak, d.SoftRestart);
            }
            else
            {
                _health.RegisterSuccess();
            }

            // P0.4 п.4: транскрипт вне модели — переживает своп и перезапуск.
            _transcript.Append("user", userPrompt);
            _transcript.Append("assistant", response);
            return response;
        }
        catch (OperationCanceledException)
        {
            // PLAN.md п.11: отмена не повреждает контекст — перезагрузка модели не нужна.
            // Убираем из истории ход пользователя, оставшийся без ответа.
            var last = _session?.History.Messages.LastOrDefault();
            if (last != null && last.AuthorRole == AuthorRole.User && last.Content == userPrompt)
                _session!.History.Messages.Remove(last);
            throw;
        }
        catch (Exception ex)
        {
            // P0.4 п.1: только нативные/инференс-сбои отравляют контекст; решение о перезапуске
            // принимает политика, а не catch-all.
            var d = BrainHealthClassify(ex);
            _isPoisoned = d.SoftRestart || d.HardRestart;
            _pendingSoftRestart = d.SoftRestart && !d.HardRestart;
            _logger.LogError(ex, "Ошибка генерации ChatBrain ({Kind}, soft={Soft}, hard={Hard})", d.Kind, d.SoftRestart, d.HardRestart);
            throw;
        }
        finally
        {
            lock (_ctsLock) { _activeInference = null; }
            linked?.Dispose();
            _inferGate.Release();
        }
    }

    /// <summary>
    /// PLAN.md п.3 (LLM-экстракция фактов): генерация во ВРЕМЕННОМ контексте от тех же весов.
    /// История диалога и KV-кэш основной сессии не затрагиваются; ошибки/отмена здесь
    /// не «отравляют» основной контекст.
    /// </summary>
    public async Task<string> GenerateIsolatedAsync(string systemPrompt, string userPrompt, int maxTokens, double temperature, CancellationToken cancellationToken)
    {
        await _inferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linked = null;
        LLamaContext? isolatedContext = null;

        try
        {
            if (!_isInitialized || _weights == null)
                throw new InvalidOperationException("ChatBrain не инициализирован.");

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_ctsLock) { _activeInference = linked; }

            var ctxParams = new ModelParams(_settings.Llm.ChatModelPath)
            {
                ContextSize = (uint)Math.Clamp(_effectiveContextSize, 512, 1024),
                BatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize),
                UBatchSize = (uint)Math.Max(32, _settings.Llm.BatchSize)
            };
            isolatedContext = _weights.CreateContext(ctxParams);
            var executor = new InteractiveExecutor(isolatedContext);

            // ChatML вручную (как в GameBrainService) — сессия не используется.
            var fullPrompt =
                $"<|im_start|>system\n{systemPrompt}<|im_end|>\n" +
                $"<|im_start|>user\n{userPrompt}<|im_end|>\n" +
                "<|im_start|>assistant\n";

            var inferenceParams = new InferenceParams
            {
                MaxTokens = Math.Max(16, maxTokens),
                AntiPrompts = new[] { "<|im_end|>", "<|endoftext|>" }.ToList(),
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = (float)temperature }
            };

            var sb = new StringBuilder();
            await foreach (var token in executor.InferAsync(fullPrompt, inferenceParams, linked.Token).ConfigureAwait(false))
                sb.Append(token);

            return ThinkingPolicy.StripThinking(sb.ToString()).Trim();
        }
        finally
        {
            lock (_ctsLock) { _activeInference = null; }
            linked?.Dispose();
            try { isolatedContext?.Dispose(); } catch { }
            _inferGate.Release();
        }
    }

    private RestartDecision BrainHealthClassify(Exception ex) => _health.Register(ex);

    private string CleanResponse(string response)
    {
        // Вырезаем раздумья (<think>…</think>), если модель их всё же выдала.
        response = ThinkingPolicy.StripThinking(response);

        foreach (var prefix in new[] { "Юи:", "Assistant:", "Ассистент:", "User:", "Пользователь:" })
        {
            if (response.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                response = response.Substring(prefix.Length).Trim();
        }
        int userIndex = response.IndexOf("\nUser:", StringComparison.OrdinalIgnoreCase);
        if (userIndex > 0) response = response.Substring(0, userIndex).Trim();

        userIndex = response.IndexOf("\nЮи:", StringComparison.OrdinalIgnoreCase);
        if (userIndex > 0) response = response.Substring(0, userIndex).Trim();

        return response;
    }

    /// <summary>
    /// PLAN.md п.2: обрезка истории по токенному бюджету, а не по фиксированным 4 сообщениям.
    /// Сохраняем system + столько последних ходов, сколько влезает в контекст
    /// (минус резерв под ответ). Последнюю пару сообщений не выкидываем никогда.
    /// Бюджет: Llm:HistoryTokenBudget, 0 = авто от фактического размера контекста.
    /// </summary>
    private void LimitHistory()
    {
        if (_session == null) return;
        var messages = _session.History.Messages;
        if (messages.Count <= 3) return;

        var system = messages.FirstOrDefault(m => m.AuthorRole == AuthorRole.System);
        var nonSystem = messages.Where(m => m.AuthorRole != AuthorRole.System).ToList();

        int budget = _settings.Llm.HistoryTokenBudget > 0
            ? _settings.Llm.HistoryTokenBudget
            : Math.Max(256, _effectiveContextSize - Math.Max(32, _settings.Llm.MaxResponseTokens) - HistorySafetyMarginTokens);

        int used = system != null ? CountTokens(system.Content) : 0;
        var keep = new List<ChatHistory.Message>();

        // От новых к старым: набираем ходы, пока хватает бюджета.
        for (int i = nonSystem.Count - 1; i >= 0; i--)
        {
            var msg = nonSystem[i];
            int cost = CountTokens(msg.Content) + 4; // служебные токены шаблона чата
            bool isLastTurn = i >= nonSystem.Count - 2;
            if (used + cost > budget && !isLastTurn && keep.Count > 0)
                break;
            keep.Add(msg);
            used += cost;
        }

        keep.Reverse();
        if (keep.Count == nonSystem.Count) return;

        messages.Clear();
        if (system != null) messages.Add(system);
        foreach (var msg in keep) messages.Add(msg);

        _logger.LogInformation("История диалога: оставлено {Kept} сообщений (~{Tokens} токенов, бюджет {Budget})",
            keep.Count, used, budget);
    }

    /// <summary>Точный подсчёт токенов токенизатором модели; при сбое — грубая оценка для кириллицы.</summary>
    private int CountTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        try
        {
            if (_weights != null)
                return _weights.Tokenize(text, false, true, Encoding.UTF8).Length;
        }
        catch { /* токенизатор недоступен — оцениваем по символам */ }
        return Math.Max(1, (text.Length + 1) / 2);
    }

    public async Task UnloadAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_ctsLock) { _activeInference?.Cancel(); }
            if (!await _inferGate.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false))
                throw new InvalidOperationException("ChatBrain занят.");
            try { ReleaseCore(); _logger.LogInformation("ChatBrain unloaded."); }
            finally { _inferGate.Release(); }
        }
        finally { _stateGate.Release(); }
    }

    private void ReleaseCore()
    {
        lock (_ctsLock) { try { _activeInference?.Cancel(); } catch { } _activeInference?.Dispose(); _activeInference = null; }
        _session = null;
        try { _context?.Dispose(); } catch { }
        try { _weights?.Dispose(); } catch { }
        _context = null; _weights = null; _isInitialized = false; _isPoisoned = false;
    }

    public void Dispose()
    {
        try { if (_inferGate.Wait(TimeSpan.FromSeconds(5))) { try { ReleaseCore(); } finally { _inferGate.Release(); } } else { ReleaseCore(); } } catch { }
        _stateGate.Dispose(); _inferGate.Dispose();
    }
}