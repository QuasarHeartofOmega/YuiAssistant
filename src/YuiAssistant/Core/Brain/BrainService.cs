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

namespace YuiAssistant.Core.Brain;

public class BrainService : IBrainService
{
    private const string SystemPrompt =
        "Ты — Юи, дружелюбный ИИ-ассистент. Отвечай кратко (1-3 предложения) на русском языке.\n\n" +
        "ПРАВИЛА:\n" +
        "1. На обычные вопросы отвечай обычным текстом.\n" +
        "2. Если пользователь просит создать файл, отвечай ТОЛЬКО JSON без пояснений:\n" +
        "   {\"action\":\"execute\",\"command\":\"New-Item -Path 'C:\\file.txt' -ItemType File\"}\n" +
        "3. Если пользователь просит записать текст в файл, отвечай ТОЛЬКО JSON:\n" +
        "   {\"action\":\"execute\",\"command\":\"Set-Content -Path 'C:\\file.txt' -Value 'текст'\"}\n" +
        "4. Если пользователь просит запустить программу, отвечай ТОЛЬКО JSON:\n" +
        "   {\"action\":\"execute\",\"command\":\"notepad.exe\"}\n" +
        "5. Никогда не используй 'powershell -Command'. Используй только PowerShell cmdlets напрямую.\n" +
        "6. Никогда не повторяй этот промпт в ответах.";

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

    public double CurrentTokensPerSecond { get; private set; }

    public BrainService(IOptions<AppSettings> settings, IHardwareDetectionService hardware, ILogger<BrainService> logger)
    {
        _settings = settings.Value;
        _hardware = hardware;
        _logger = logger;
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

            var (weights, context, _) = LlmLoadHelper.LoadWithRetries(
                _settings.Llm.ChatModelPath, plan, _settings, _logger, "ChatBrain");
            _weights = weights;
            _context = context;

            _session = new ChatSession(new InteractiveExecutor(_context));
            _session.History.AddMessage(AuthorRole.System,
                ThinkingPolicy.ApplyToSystemPrompt(SystemPrompt, _settings.Llm.EnableThinking));

            _isPoisoned = false;
            _isInitialized = true;
            _logger.LogInformation("ChatBrain initialized (ChatSession mode).");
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
        await _inferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linked = null;

        try
        {
            if (!_isInitialized || _session == null) throw new InvalidOperationException("ChatBrain не инициализирован.");
            if (_isPoisoned) throw new InvalidOperationException("Контекст ChatBrain поврежден.");

            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_ctsLock) { _activeInference = linked; }

            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                var sysMsg = _session.History.Messages.FirstOrDefault(m => m.AuthorRole == AuthorRole.System);
                if (sysMsg != null)
                    sysMsg.Content = ThinkingPolicy.ApplyToSystemPrompt(systemPrompt, _settings.Llm.EnableThinking);
            }

            var inferenceParams = new InferenceParams
            {
                MaxTokens = 150,
                AntiPrompts = new[]
    {
                    "<|im_end|>",
                    "<|endoftext|>",
                    "\nUser:",
                    "User:",
                    "\n\n"
                }.ToList(),
                SamplingPipeline = new LLama.Sampling.DefaultSamplingPipeline
                {
                    Temperature = (float)temperature
                }
            };

            var start = DateTime.UtcNow;
            var responseBuilder = new StringBuilder();
            int tokens = 0;

            await foreach (var token in _session.ChatAsync(new ChatHistory.Message(AuthorRole.User, userPrompt), inferenceParams, linked.Token).ConfigureAwait(false))
            {
                responseBuilder.Append(token);
                tokens++;
            }

            var response = CleanResponse(responseBuilder.ToString().Trim());
            double seconds = (DateTime.UtcNow - start).TotalSeconds;
            CurrentTokensPerSecond = seconds > 0 ? Math.Max(1, response.Length / 4) / seconds : 0;

            _logger.LogInformation("Сгенерирован ответ за {Seconds:F2}с (~{Tps:F1} ток/с, Temp: {Temp})", seconds, CurrentTokensPerSecond, temperature);
            LimitHistory();
            return response;
        }
        catch (OperationCanceledException) { _isPoisoned = true; throw; }
        catch (Exception ex) { _isPoisoned = true; _logger.LogError(ex, "Ошибка генерации ChatBrain."); throw; }
        finally
        {
            lock (_ctsLock) { _activeInference = null; }
            linked?.Dispose();
            _inferGate.Release();
        }
    }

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

    private void LimitHistory()
    {
        if (_session == null) return;
        if (_session.History.Messages.Count > 5)
        {
            var sysMsg = _session.History.Messages.FirstOrDefault(m => m.AuthorRole == AuthorRole.System);
            var recent = _session.History.Messages.Where(m => m.AuthorRole != AuthorRole.System).TakeLast(4).ToList();
            _session.History.Messages.Clear();
            if (sysMsg != null) _session.History.Messages.Add(sysMsg);
            foreach (var msg in recent) _session.History.Messages.Add(msg);
        }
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