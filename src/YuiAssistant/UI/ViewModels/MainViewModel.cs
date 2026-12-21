using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using YuiAssistant.Core.Context;
using YuiAssistant.Core.Logging;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;
using YuiAssistant.Services.Avatar;

namespace YuiAssistant.UI.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly IOrchestratorService _orchestrator;
    private readonly IBrainService _chatBrain;
    private readonly IVoiceService _voiceService;
    private readonly ContextBus _bus;
    private readonly IExecutorService _executorService;
    private readonly IMemoryService _memory;
    private readonly AvatarService _avatar;
    private readonly ILogger<MainViewModel> _logger;
    private readonly ISessionLogger _sessionLogger;


    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    // Коллекции
    public ObservableCollection<ChatMessage> ChatHistory { get; } = new();
    public ObservableCollection<string> RecentVoiceCommands { get; } = new();
    public ObservableCollection<string> SessionLogs { get; } = new();

    // Свойства
    private string _userInput = string.Empty;
    public string UserInput
    {
        get => _userInput;
        set { _userInput = value; OnPropertyChanged(); }
    }

    private AssistantState _assistantState = AssistantState.Idle;
    public AssistantState AssistantState
    {
        get => _assistantState;
        set
        {
            _assistantState = value;
            _avatar.CurrentState = value; // аватар следует состоянию (PLAN.md п.8)
            UpdateStatusIndicators();
            OnPropertyChanged();
        }
    }

    private double _sidebarWidth = 0;
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set { _sidebarWidth = value; OnPropertyChanged(); }
    }

    private bool _isMicActive;
    public bool IsMicActive
    {
        get => _isMicActive;
        set { _isMicActive = value; OnPropertyChanged(); }
    }

    private string _statusText = "Неактивен";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    private SolidColorBrush _statusDotColor = new SolidColorBrush(Color.FromRgb(117, 117, 117));
    public SolidColorBrush StatusDotColor
    {
        get => _statusDotColor;
        set { _statusDotColor = value; OnPropertyChanged(); }
    }

    /// <summary>P0.3 п.4: текущая цель игры (меняется голосом) — для UI.</summary>
    public string GameGoal => _bus?.CurrentGoal ?? string.Empty;

    /// <summary>P0.3: фактический режим резидентности (Dual/Swap) — для UI.</summary>
    public string ResidencyText => _bus?.Residency.ToString() ?? "Swap";

    private void OnContextChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.Invoke(() =>
        {
            UpdateStatusIndicators();
            OnPropertyChanged(nameof(GameGoal));
            OnPropertyChanged(nameof(ResidencyText));
        });
    }

    /// <summary>P0.3 п.4: применение игрового интента (голос/JSON модели) к шине контекста.</summary>
    private bool ApplyGoalIntent(GoalIntent intent)
    {
        string reply;
        switch (intent.Kind)
        {
            case GoalIntentKind.SetGoal:
                _bus.SetGoal(intent.Goal, intent.Reason);
                reply = $"Принял. Новая цель: {intent.Goal}.";
                break;
            case GoalIntentKind.Pause:
                _bus.Pause(intent.Reason);
                reply = "Остановил игру. Скажи «продолжай», когда нужно.";
                break;
            case GoalIntentKind.Resume:
                _bus.Resume(intent.Reason);
                reply = "Продолжаю игру.";
                break;
            default:
                return false;
        }
        ChatHistory.Add(new ChatMessage { Role = "Юи", Message = reply });
        _logger.LogInformation("GAME_INTENT: {Kind} {Goal}", intent.Kind, intent.Goal);
        _ = _voiceService.SpeakAsync(reply, _cts.Token);
        return true;
    }

    private double _chatTemperature = 0.5; // PLAN.md п.7; перекрывается Llm:ChatTemperature
    public double ChatTemperature
    {
        get => _chatTemperature;
        set { _chatTemperature = value; OnPropertyChanged(); }
    }

    /// <summary>Аватар с состояниями (PLAN.md п.8): биндинг ImageSource в MainWindow.</summary>
    public AvatarService Avatar => _avatar;

    private int _ttsVolume = 100;
    public int TtsVolume
    {
        get => _ttsVolume;
        set { _ttsVolume = value; OnPropertyChanged(); }
    }

    private class CommandPayload
    {
        public string Action { get; set; } = "";
        public string Command { get; set; } = "";
    }


    public ICommand ClearChatCommand { get; }
    // Команды
    public ICommand SendMessageCommand { get; }
    public ICommand CopyMessageCommand { get; }
    public ICommand CopyLastResponseCommand { get; }
    public ICommand ToggleMicCommand { get; }
    public ICommand ToggleSidebarCommand { get; }
    public ICommand ToggleHistoryCommand { get; }
    public ICommand MinimizeWindowCommand { get; }
    public ICommand MaximizeWindowCommand { get; }
    public ICommand CloseWindowCommand { get; }
    public ICommand OpenSettingsCommand { get; }

    public MainViewModel(
        IOrchestratorService orchestrator,
        IBrainService chatBrain,
        IVoiceService voiceService,
        ContextBus bus,
        IExecutorService executorService,
        IMemoryService memory,
        AvatarService avatar,
        IOptions<AppSettings> settings,
        ILogger<MainViewModel> logger,
        ISessionLogger sessionLogger)
    {
        _orchestrator = orchestrator;
        _chatBrain = chatBrain;
        _voiceService = voiceService;
        _bus = bus;
        _bus.Changed += OnContextChanged;
        _executorService = executorService;
        _memory = memory;
        _avatar = avatar;
        ChatTemperature = settings.Value.Llm.ChatTemperature;
        _logger = logger;
        _sessionLogger = sessionLogger;

        // Инициализация команд
        ClearChatCommand = new RelayCommand(() => ChatHistory.Clear());
        SendMessageCommand = new AsyncRelayCommand(SendMessageAsync);
        CopyMessageCommand = new RelayCommand<string?>(CopyToClipboard);
        CopyLastResponseCommand = new RelayCommand(CopyLastResponse);
        ToggleMicCommand = new RelayCommand(ToggleMic);

        ToggleSidebarCommand = new RelayCommand(() => SidebarWidth = SidebarWidth > 0 ? 0 : 280);
        ToggleHistoryCommand = new RelayCommand(() => SidebarWidth = SidebarWidth > 0 ? 0 : 280);

        MinimizeWindowCommand = new RelayCommand(() =>
        {
            if (Application.Current.MainWindow != null)
                Application.Current.MainWindow.WindowState = WindowState.Minimized;
        });

        MaximizeWindowCommand = new RelayCommand(() =>
        {
            if (Application.Current.MainWindow != null)
                Application.Current.MainWindow.WindowState = Application.Current.MainWindow.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        });

        CloseWindowCommand = new RelayCommand(() => Application.Current.Shutdown());
        OpenSettingsCommand = new RelayCommand(OpenSettings);

        // Подписка на логи
        _sessionLogger.OnLogWritten += log => Application.Current.Dispatcher.Invoke(() => {
            SessionLogs.Add(log);
            if (SessionLogs.Count > 500) SessionLogs.RemoveAt(0);
        });

        // Подписка на голос
        _voiceService.OnSpeechRecognized += OnSpeechRecognized;

        _ = InitializeAsync();
    }

    private void UpdateStatusIndicators()
    {
        var color = AssistantState switch
        {
            AssistantState.Listening => Color.FromRgb(0, 120, 212),
            AssistantState.Thinking => Color.FromRgb(255, 165, 0),
            AssistantState.Talking => Color.FromRgb(0, 200, 83),
            AssistantState.Error => Color.FromRgb(255, 61, 0),
            _ => Color.FromRgb(117, 117, 117)
        };

        StatusText = AssistantState switch
        {
            AssistantState.Listening => "Слушаю",
            AssistantState.Thinking => "Думаю",
            AssistantState.Talking => "Говорю",
            AssistantState.Error => "Ошибка",
            _ => "Неактивен"
        };

        StatusDotColor = new SolidColorBrush(color);

        // P0.3: смена Dual/Swap и цель игры видны в статусе — UI уведомляется шиной.
        var bus = _bus;
        if (bus != null)
            StatusText += bus.GameSessionActive
                ? $" · {(bus.IsPaused ? "игра: пауза" : "игра: " + bus.CurrentGoal)} · {bus.Residency}"
                : $" · {bus.Residency}";
    }

    private async Task InitializeAsync()
    {
        AssistantState = AssistantState.Thinking;
        try
        {
            await _voiceService.InitializeAsync(_cts.Token);
            await _orchestrator.SwapToChatAsync(_cts.Token);
            AssistantState = AssistantState.Idle;
            _logger.LogInformation("Приложение полностью готово к работе.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка инициализации");
            AssistantState = AssistantState.Error;
        }
    }

    private void ToggleMic()
    {
        IsMicActive = !IsMicActive;
        if (IsMicActive)
        {
            _voiceService.StartContinuousListening();
            AssistantState = AssistantState.Listening;
        }
        else
        {
            _voiceService.StopContinuousListening();
            AssistantState = AssistantState.Idle;
        }
    }

    private void OnSpeechRecognized(string text)
    {
        if (!IsMicActive || string.IsNullOrWhiteSpace(text)) return;

        Application.Current.Dispatcher.Invoke(async () =>
        {
            RecentVoiceCommands.Insert(0, text);
            if (RecentVoiceCommands.Count > 5) RecentVoiceCommands.RemoveAt(5);

            UserInput = text;
            IsMicActive = false;
            _voiceService.StopContinuousListening();
            await SendMessageAsync();
        });
    }

    private async Task SendMessageAsync()
    {
        if (string.IsNullOrWhiteSpace(UserInput) || !await _sendGate.WaitAsync(0, _cts.Token)) return;

        string userMessage = UserInput;
        UserInput = string.Empty;

        // Добавляем сообщение пользователя в историю
        ChatHistory.Add(new ChatMessage { Role = "Вы", Message = userMessage });

        _logger.LogInformation("USER_INPUT: {Message}", userMessage);
        AssistantState = AssistantState.Thinking;

        try
        {
            // Долговременная память (PLAN.md п.3): явная команда «запомни…» —
            // детерминированно, без обращения к LLM.
            if (await TryHandleRememberCommandAsync(userMessage))
                return;

            // P0.3 п.4: игровые интенты голоса — детерминированно, без обращения к LLM.
            var phrase = GoalIntentParser.ParseUserPhrase(userMessage);
            if (phrase.Kind != GoalIntentKind.None && ApplyGoalIntent(phrase))
                return;
            // P0.3 п.2: ВСЕ обращения к мозгам — только через оркестратор. Прямой вызов
            // SwapToChatAsync + GenerateResponseAsync миновал очередь: игровой воркер мог
            // выгрузить ChatBrain посреди генерации ответа. Голос = Preemptive в полосе Chat.
            var memoryContext = await BuildMemoryContextAsync(userMessage);
            string response = await _orchestrator.EnqueueAsync(
                token => _chatBrain.GenerateResponseAsync(memoryContext, userMessage, ChatTemperature, token),
                QueuePriority.Preemptive, _cts.Token, BrainType.Chat);

            // P0.3 п.4: модель могла вернуть игровую команду (game_goal/pause/resume).
            var modelIntent = GoalIntentParser.ParseModelCommand(response);
            if (modelIntent.Kind != GoalIntentKind.None && ApplyGoalIntent(modelIntent))
                return;

            var (isCommand, command) = TryParseCommand(response);
            string finalResponse = response;

            if (isCommand && !string.IsNullOrWhiteSpace(command))
            {
                _logger.LogInformation("Запрошена команда: {Command}", command);
                var result = await _executorService.ExecutePowerShellAsync(command, 5000, _cts.Token);
                finalResponse = $"Команда завершена. Код: {result.ExitCode}.\n{result.Output}\n{result.Error}".Trim();
            }

            // Добавляем ответ ассистента в историю
            ChatHistory.Add(new ChatMessage { Role = "Юи", Message = finalResponse });

            _logger.LogInformation("AI_OUTPUT: {Message}", finalResponse);

            // Краткосрочная память сессии + эвристики извлечения фактов (PLAN.md п.3).
            await RememberTurnAsync(userMessage, finalResponse);

            AssistantState = AssistantState.Talking;

            await _voiceService.SpeakAsync(finalResponse, _cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка при генерации ответа.");
            ChatHistory.Add(new ChatMessage { Role = "Ошибка", Message = "Произошла ошибка при обработке запроса." });
        }
        finally
        {
            AssistantState = AssistantState.Idle;
            if (IsMicActive) _voiceService.StartContinuousListening();
            _sendGate.Release();
        }
    }

    // ==========================================
    // ДОЛГОВРЕМЕННАЯ ПАМЯТЬ (PLAN.md, п.3 — базовая интеграция)
    // ==========================================

    private static readonly Regex RememberCommandRegex = new(
        @"^\s*(?:запомни|запомнить|remember)\b\s*[:,]?\s*(?:что|that)?\s*(?<fact>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly (Regex Pattern, string Prefix)[] FactPatterns =
    {
        (new Regex(@"\bменя зовут\s+(.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Имя пользователя: "),
        (new Regex(@"\bя живу в\s+(.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Пользователь живёт в: "),
        (new Regex(@"\bя из\s+(.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Пользователь из: "),
        (new Regex(@"\bя люблю\s+(.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Пользователь любит: "),
        (new Regex(@"\bмне нравится\s+(.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Пользователю нравится: "),
    };

    /// <summary>«Запомни, что…» / «remember that…» — сохраняем факт и подтверждаем голосом, без LLM.</summary>
    private async Task<bool> TryHandleRememberCommandAsync(string userMessage)
    {
        var match = RememberCommandRegex.Match(userMessage);
        if (!match.Success) return false;

        var fact = match.Groups["fact"].Value.Trim().TrimEnd('.', '!');
        if (fact.Length == 0) return false;

        try
        {
            await _memory.AppendLongTermFactAsync(fact, _cts.Token);
            _logger.LogInformation("Долговременная память: факт сохранён — {Fact}", fact);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось сохранить факт в долговременную память");
            ChatHistory.Add(new ChatMessage { Role = "Ошибка", Message = "Не удалось сохранить факт в память." });
            return true;
        }

        var confirmation = $"Запомнила: {fact}";
        ChatHistory.Add(new ChatMessage { Role = "Юи", Message = confirmation });
        AssistantState = AssistantState.Talking;
        await _voiceService.SpeakAsync(confirmation, _cts.Token);
        return true;
    }

    /// <summary>Релевантные факты из памяти → дополнительный системный контекст для мозга.</summary>
    private async Task<string> BuildMemoryContextAsync(string userMessage)
    {
        try
        {
            var facts = await _memory.RetrieveFactsAsync(userMessage, 3, _cts.Token);
            // P0.3 п.4: Chat-мозг видит цель/паузу/события агента — «что ты делаешь?» работает.
            var gameContext = _bus?.BuildChatContext() ?? string.Empty;
            if (facts.Count == 0) return gameContext;

            _logger.LogInformation("Долговременная память: подобрано {Count} факт(ов) для контекста", facts.Count);
            return "Известные факты из долговременной памяти (используй, если они относятся к вопросу):\n- " +
                   string.Join("\n- ", facts) +
                   (gameContext.Length > 0 ? "\n\n" + gameContext : string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось получить факты из памяти — продолжаем без них");
            return string.Empty;
        }
    }

    /// <summary>После ответа: краткосрочная память сессии + значимые факты по эвристикам.</summary>
    private async Task RememberTurnAsync(string userMessage, string assistantResponse)
    {
        try
        {
            await _memory.SaveShortTermAsync("last_user_message", userMessage, _cts.Token);
            await _memory.SaveShortTermAsync("last_assistant_response", assistantResponse, _cts.Token);

            var fact = TryExtractFact(userMessage);
            if (fact != null)
            {
                await _memory.AppendLongTermFactAsync(fact, _cts.Token);
                _logger.LogInformation("Долговременная память: извлечён факт — {Fact}", fact);
            }

            // PLAN.md п.3 (LLM-экстракция): фоном, чтобы не задерживать TTS и следующий ввод.
            // Инференс сериализуется с чатом через гейт мозга; отмена при выходе приложения.
            _ = Task.Run(async () =>
            {
                try
                {
                    var saved = await _memory.ExtractAndStoreFactsAsync(userMessage, assistantResponse, _cts.Token);
                    if (saved > 0)
                        _logger.LogInformation("Долговременная память: LLM-экстракция сохранила {Count} факт(ов)", saved);
                }
                catch (OperationCanceledException) { /* выход приложения */ }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Фоновая LLM-экстракция фактов не удалась");
                }
            }, _cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось обновить память после ответа");
        }
    }

    private static string? TryExtractFact(string userMessage)
    {
        var text = userMessage.Trim().TrimEnd('.', '!', '?');
        foreach (var (pattern, prefix) in FactPatterns)
        {
            var match = pattern.Match(text);
            var value = match.Success ? match.Groups[1].Value.Trim() : string.Empty;
            if (value.Length > 1)
                return prefix + value;
        }
        return null;
    }

    private void CopyLastResponse()
    {
        var lastMsg = ChatHistory.LastOrDefault(m => m.Role == "Юи");
        if (lastMsg != null)
        {
            try { Clipboard.SetText(lastMsg.Message); }
            catch { }
        }
    }

    private void CopyToClipboard(string? message)
    {
        if (!string.IsNullOrEmpty(message))
        {
            try { Clipboard.SetText(message); }
            catch { }
        }
    }

    private void OpenSettings()
    {
        MessageBox.Show($"Настройки хранятся в файле appsettings.json\n\nТекущий лог-файл:\n{_sessionLogger.CurrentLogFilePath}",
                        "Настройки", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private (bool isCommand, string command) TryParseCommand(string response)
    {
        // Ищем первый JSON-объект
        int first = response.IndexOf('{');
        if (first < 0) return (false, string.Empty);

        int last = response.IndexOf('}', first);
        if (last < 0) return (false, string.Empty);

        try
        {
            var jsonStr = response.Substring(first, last - first + 1);
            var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var cmdObj = System.Text.Json.JsonSerializer.Deserialize<CommandPayload>(jsonStr, options);

            // СТРОГАЯ ПРОВЕРКА: только action="execute" И валидный command
            if (cmdObj != null &&
                cmdObj.Action?.ToLower() == "execute" &&
                !string.IsNullOrWhiteSpace(cmdObj.Command) &&
                cmdObj.Command.ToLower() != "not_found" &&
                cmdObj.Command.ToLower() != "null" &&
                cmdObj.Command.ToLower() != "none")
            {
                return (true, cmdObj.Command);
            }
        }
        catch
        {
            // JSON невалидный — это обычный текст
        }

        return (false, string.Empty);
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

// ==========================================
// ВСПОМОГАТЕЛЬНЫЕ КЛАССЫ КОМАНД
// ==========================================

public class RelayCommand : ICommand
{
    private readonly Action _execute;
    public RelayCommand(Action execute) => _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _execute();
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute == null || _canExecute((T?)parameter);
    public void Execute(object? parameter) => _execute((T?)parameter);

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    public AsyncRelayCommand(Func<Task> execute) => _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    public bool CanExecute(object? parameter) => true;

    public async void Execute(object? parameter)
    {
        try { await _execute(); }
        catch (Exception ex)
        {
            // Логируем или игнорируем, чтобы приложение не падало из-за async void
            System.Diagnostics.Debug.WriteLine($"AsyncRelayCommand error: {ex.Message}");
        }
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

// ==========================================
// МОДЕЛЬ СООБЩЕНИЯ ЧАТА
// ==========================================

public class ChatMessage
{
    public string Role { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    // Свойство для выравнивания в XAML (Вы - справа, Юи - слева)
    public System.Windows.HorizontalAlignment Alignment =>
        Role == "Вы" ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Left;
}