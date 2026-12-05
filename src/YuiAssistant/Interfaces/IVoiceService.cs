using System;
using System.Threading;
using System.Threading.Tasks;

namespace YuiAssistant.Interfaces;

public interface IVoiceService : IDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<string?> ListenAsync(CancellationToken cancellationToken);

    Task<bool> CheckWakeWordAsync(short[] audioBuffer, CancellationToken cancellationToken);

    Task SpeakAsync(string text, CancellationToken cancellationToken);

    void MuteMicrophone(bool isMuted);
    void MuteAssistant(bool isMuted);

    void StartContinuousListening();
    void StopContinuousListening();

    event Action<string> OnSpeechRecognized;

    bool IsMicMuted { get; }
    bool IsAssistantMuted { get; }
}