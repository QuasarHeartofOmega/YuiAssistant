using System;

namespace YuiAssistant.Core.Voice;

/// <summary>
/// P1.4 п.3: гистерезис порога wake-word. Одиночный ложный кадр не активирует ассистента
/// (нужно activateHits подряд), а активация не «дрожит» — держится releaseMs после последнего
/// срабатывания. Чистая логика с инъекцией времени — покрыта тестами.
/// </summary>
public sealed class WakeWordHysteresis
{
    private readonly int _activateHits;
    private readonly TimeSpan _release;
    private int _consecutive;
    private bool _active;
    private DateTime _lastDetectedUtc;

    public WakeWordHysteresis(int activateHits = 2, int releaseMs = 1500)
    {
        _activateHits = Math.Max(1, activateHits);
        _release = TimeSpan.FromMilliseconds(Math.Max(0, releaseMs));
    }

    public bool IsActive => _active;

    /// <summary>Скармливает результат кадра; возвращает стабильное состояние активации.</summary>
    public bool Register(bool detected, DateTime nowUtc)
    {
        if (detected)
        {
            _consecutive++;
            _lastDetectedUtc = nowUtc;
            if (_consecutive >= _activateHits)
                _active = true;
        }
        else
        {
            _consecutive = 0;
            if (_active && nowUtc - _lastDetectedUtc >= _release)
                _active = false;
        }
        return _active;
    }

    public void Reset()
    {
        _consecutive = 0;
        _active = false;
        _lastDetectedUtc = default;
    }
}
