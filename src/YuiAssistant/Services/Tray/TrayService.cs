using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Extensions.Logging;
using System;
using System.Windows;
using YuiAssistant.Interfaces;
using YuiAssistant.UI;
using YuiAssistant.UI.ViewModels; // <-- ДОБАВЛЕНО для RelayCommand

namespace YuiAssistant.Services.Tray;

public class TrayService : IDisposable
{
    private readonly ILogger<TrayService> _logger;
    private TaskbarIcon? _trayIcon;
    private Action? _onExitRequested;

    public TrayService(ILogger<TrayService> logger)
    {
        _logger = logger;
    }

    public void Initialize(Action onExitRequested)
    {
        _onExitRequested = onExitRequested;

        _trayIcon = new TaskbarIcon
        {
            Icon = new System.Drawing.Icon("Assets/yui_icon.ico"),
            ToolTipText = "Yui Assistant (Offline)",
            LeftClickCommand = new RelayCommand(ShowMainWindow),
            ContextMenu = new System.Windows.Controls.ContextMenu
            {
                Items =
                {
                    new System.Windows.Controls.MenuItem { Header = "Открыть", Command = new RelayCommand(ShowMainWindow) },
                    new System.Windows.Controls.MenuItem { Header = "Выход", Command = new RelayCommand(ExitApplication) }
                }
            }
        };

        _logger.LogInformation("Tray service initialized.");
    }

    private void ShowMainWindow()
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            foreach (Window window in Application.Current.Windows)
            {
                if (window is MainWindow mw)
                {
                    mw.Show();
                    mw.WindowState = WindowState.Normal;
                    mw.Activate();
                    break;
                }
            }
        });
    }

    private void ExitApplication()
    {
        _logger.LogInformation("Exit requested from tray.");
        _onExitRequested?.Invoke();
    }

    public void Dispose()
    {
#pragma warning disable CA1416
        _trayIcon?.Dispose();
#pragma warning restore CA1416
    }
}