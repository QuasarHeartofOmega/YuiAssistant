using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using YuiAssistant.Models;

namespace YuiAssistant.Services.Avatar;

public class AvatarService : INotifyPropertyChanged
{
    private AssistantState _currentState = AssistantState.Idle;

    public AssistantState CurrentState
    {
        get => _currentState;
        set
        {
            if (_currentState != value)
            {
                _currentState = value;
                OnPropertyChanged();
            }
        }
    }

    public string CurrentImageUri
    {
        get
        {
            // PLAN.md п.8: Assets копируются в вывод как файлы (None/PreserveNewest),
            // а не как Resource-сборка, поэтому pack:// не работает.
            // Отдаём абсолютный файловый путь — WPF конвертирует его в ImageSource.
            var fileName = CurrentState switch
            {
                AssistantState.Listening => "avatar_listening.png",
                AssistantState.Thinking => "avatar_thinking.png",
                AssistantState.Talking => "avatar_talking.png",
                AssistantState.Gaming => "avatar_gaming.png",
                AssistantState.Error => "avatar_error.png",
                _ => "avatar_idle.png"
            };
            return Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName == nameof(CurrentState))
        {
            OnPropertyChanged(nameof(CurrentImageUri));
        }
    }
}
