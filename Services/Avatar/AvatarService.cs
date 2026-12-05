using System;
using System.ComponentModel;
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
            return CurrentState switch
            {
                AssistantState.Idle => "pack://application:,,,/Assets/avatar_idle.png",
                AssistantState.Listening => "pack://application:,,,/Assets/avatar_listening.png",
                AssistantState.Thinking => "pack://application:,,,/Assets/avatar_thinking.png",
                AssistantState.Talking => "pack://application:,,,/Assets/avatar_talking.png",
                AssistantState.Gaming => "pack://application:,,,/Assets/avatar_gaming.png",
                AssistantState.Error => "pack://application:,,,/Assets/avatar_error.png",
                _ => "pack://application:,,,/Assets/avatar_idle.png"
            };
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