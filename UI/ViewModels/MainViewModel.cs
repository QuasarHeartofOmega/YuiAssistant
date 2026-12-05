using Microsoft.Extensions.Logging;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using YuiAssistant.Core.Logging;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.UI.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly IOrchestratorService _orchestrator;
    private readonly IBrainService _chatBrain;
    private readonly IGameBrainService _gameBrain;
    private readonly IVoiceService _voiceService;
    private readonly IGameControlService _gameControl;
    private readonly IExecutorService _executorService;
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

    private double _chatTemperature = 0.7;
    public double ChatTemperature
    {
        get => _chatTemperature;
        set { _chatTemperature = value; OnPropertyChanged(); }
    }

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
        IGameBrainService gameBrain,
        IVoiceService voiceService,
        IGameControlService gameControl,
        IExecutorService executorService,
        ILogger<MainViewModel> logger,
        ISessionLogger sessionLogger)
    {
        _orchestrator = orchestrator;
        _chatBrain = chatBrain;
        _gameBrain = gameBrain;
        _voiceService = voiceService;
        _gameControl = gameControl;
        _executorService = executorService;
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
            await _orchestrator.SwapToChatAsync(_cts.Token);

            string response = await _chatBrain.GenerateResponseAsync("", userMessage, ChatTemperature, _cts.Token);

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