using System.Threading;
using System.Threading.Tasks;
using System;
using System.IO;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Core.Brain;
using YuiAssistant.Core.Executor;
using YuiAssistant.Core.Hardware;
using YuiAssistant.Core.Logging;
using YuiAssistant.Core.Memory;
using YuiAssistant.Core.Orchestrator;
using YuiAssistant.Core.Safety;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;
using YuiAssistant.Services.Avatar;
using YuiAssistant.Services.GameControl;
using YuiAssistant.Services.Tray;
using YuiAssistant.Services.Voice;
using YuiAssistant.UI;
using YuiAssistant.UI.ViewModels;

namespace YuiAssistant;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private TrayService? _trayService;
    private CustomFileLoggerProvider? _fileLoggerProvider;
    private CancellationTokenSource? _appCts;
    private IGameControlService? _gameControl;
    private volatile GameVisionDto? _latestVision;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        // Выбор бэкенда llama.cpp (CUDA12/Vulkan/CPU) и загрузка нативных библиотек —
        // строго ДО первого обращения к API LLamaSharp (иначе резолвер не перехватить).
        _serviceProvider.GetRequiredService<IHardwareDetectionService>().InitializeBackend();

        // HTTP-мост с модом Minecraft: /vision, /state → GameBrain → /action (см. docs/MOD-API.md).
        _appCts = new CancellationTokenSource();
        StartGameBridge(_serviceProvider, _appCts.Token);

        _trayService = _serviceProvider.GetRequiredService<TrayService>();
        _trayService.Initialize(() => Shutdown());

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }

    private void ConfigureServices(IServiceCollection services)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
            .AddJsonFile("Config/appsettings.json", optional: false, reloadOnChange: true)
            .Build();

        services.Configure<AppSettings>(configuration);

        // Кастомный файловый логгер (новый файл на каждую сессию)
        string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
        _fileLoggerProvider = new CustomFileLoggerProvider(logPath);

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddProvider(_fileLoggerProvider);
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Регистрируем ISessionLogger как singleton
        services.AddSingleton<ISessionLogger>(_fileLoggerProvider);

        // Основные сервисы
        services.AddSingleton<IHardwareDetectionService, HardwareDetectionService>();
        services.AddSingleton<IBrainService, BrainService>();
        services.AddSingleton<IGameBrainService, GameBrainService>();
        services.AddSingleton<Core.Context.ContextBus>();
        services.AddSingleton<IOrchestratorService, OrchestratorService>();
        services.AddSingleton<IVoiceService, VoiceService>();
        services.AddSingleton<IGameControlService, GameControlService>();
        services.AddSingleton<IEmbeddingService, EmbeddingService>();
        services.AddSingleton<IMemoryService, MemoryService>();
        services.AddSingleton<IExecutorService, ExecutorService>();
        services.AddSingleton<ISafetyService, SafetyService>();
        services.AddSingleton<AvatarService>();
        services.AddSingleton<TrayService>();

        // UI
        services.AddTransient<MainWindow>();
        services.AddTransient<MainViewModel>();
    }

    /// <summary>
    /// Игровой цикл: мод шлёт /vision и /state; по каждому /state ставим в очередь
    /// оркестратора решение GameBrain (Low-приоритет, чтобы не перебивать голосовые команды),
    /// результат кладём в /action для polling'а модом.
    /// </summary>
    private void StartGameBridge(ServiceProvider provider, CancellationToken ct)
    {
        var logger = provider.GetRequiredService<ILogger<App>>();
        var orchestrator = provider.GetRequiredService<IOrchestratorService>();
        var bus = provider.GetRequiredService<Core.Context.ContextBus>();

        // P1.1: мост контракта v2 — состояние/зрение/события будят GameLane, решение = навык.
        var v2Settings = provider.GetRequiredService<IOptions<AppSettings>>().Value;
        var control = provider.GetRequiredService<IGameControlService>();
        var gameBrainV2 = provider.GetRequiredService<IGameBrainService>();
        SmartStateV2Dto? lastStateV2 = null;
        GameVisionV2Dto? lastVisionV2 = null;

        void EnqueueSkillDecision()
        {
            var state = lastStateV2;
            if (state == null) return;
            _ = orchestrator.EnqueueAsync<object?>(async token =>
            {
                var skill = await gameBrainV2.DecideSkillAsync(state, lastVisionV2, v2Settings.Game.Goal, token).ConfigureAwait(false);
                if (skill != null) await control.SendSkillAsync(skill, token).ConfigureAwait(false);
                return null;
            }, QueuePriority.Normal, ct, BrainType.Game);
        }

        control.OnStateV2Received += s => { lastStateV2 = s; EnqueueSkillDecision(); };
        control.OnVisionV2Received += v => { lastVisionV2 = v; };
        control.OnModEvent += _ => EnqueueSkillDecision();   // немедленная побудка вне таймера


        // P0.3: переоценка резидентности — раз в минуту (освободилась память → Swap→Dual)
        // и по старту игровой сессии. Смена режима уходит в шину, UI её показывает.
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await orchestrator.ReevaluateResidencyAsync(ct).ConfigureAwait(false);
                    bus.SetResidency(orchestrator.Residency);
                    await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { /* переоценка не критична: повторим через минуту */ }
            }
        }, ct);
        var gameBrain = provider.GetRequiredService<IGameBrainService>();
        var settings = provider.GetRequiredService<IOptions<AppSettings>>().Value;
        _gameControl = provider.GetRequiredService<IGameControlService>();

        _gameControl.OnVisionReceived += vision => _latestVision = vision;

        _gameControl.OnStateReceived += state =>
        {
            _ = orchestrator.EnqueueAsync<object?>(async token =>
            {
                try
                {
                    // P0.3: нужный мозг и резидентность обеспечивает полоса Game — ручной SwapToGame не нужен.
                    var action = await gameBrain.DecideActionAsync(
                        _latestVision ?? new GameVisionDto(), state, settings.Game.Goal, token).ConfigureAwait(false);
                    if (action != null)
                        await _gameControl!.SendActionAsync(action, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { /* выход приложения */ }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Ошибка игрового цикла (state → GameBrain → action)");
                }
                return null;
            }, QueuePriority.Low, ct, BrainType.Game);
        };

        _ = Task.Run(async () =>
        {
            try
            {
                await _gameControl.StartListeningAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "GameControl HTTP listener остановился");
            }
        }, ct);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _appCts?.Cancel();
        _gameControl?.Dispose();
        _appCts?.Dispose();
        _fileLoggerProvider?.Dispose();
        _trayService?.Dispose();
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}