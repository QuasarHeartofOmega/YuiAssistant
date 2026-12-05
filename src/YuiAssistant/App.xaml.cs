using System;
using System.IO;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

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
        services.AddSingleton<IOrchestratorService, OrchestratorService>();
        services.AddSingleton<IVoiceService, VoiceService>();
        services.AddSingleton<IGameControlService, GameControlService>();
        services.AddSingleton<IMemoryService, MemoryService>();
        services.AddSingleton<IExecutorService, ExecutorService>();
        services.AddSingleton<ISafetyService, SafetyService>();
        services.AddSingleton<AvatarService>();
        services.AddSingleton<TrayService>();

        // UI
        services.AddTransient<MainWindow>();
        services.AddTransient<MainViewModel>();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _fileLoggerProvider?.Dispose();
        _trayService?.Dispose();
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}