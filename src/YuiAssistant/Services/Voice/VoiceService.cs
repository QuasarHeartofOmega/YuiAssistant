using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.Wave;
using Vosk;
using Whisper.net;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Services.Voice;

public class VoiceService : IVoiceService
{
    private readonly AppSettings _settings;
    private readonly ILogger<VoiceService> _logger;

    private Model? _voskModel;
    private VoskRecognizer? _voskRecognizer;
    private WhisperProcessor? _whisperProcessor;
    private WaveInEvent? _waveIn;
    private CancellationTokenSource? _listeningCts;

    public bool IsMicMuted { get; private set; }
    public bool IsAssistantMuted { get; private set; }

    public event Action<string>? OnSpeechRecognized;

    public VoiceService(IOptions<AppSettings> settings, ILogger<VoiceService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            try
            {
                _voskModel = new Model(_settings.Voice.VoskModelPath);
                _voskRecognizer = new VoskRecognizer(_voskModel, 16000.0f);
                _voskRecognizer.SetWords(true);

                var whisperFactory = WhisperFactory.FromPath(_settings.Voice.WhisperModelPath);
                _whisperProcessor = whisperFactory.CreateBuilder()
                    .WithLanguage("ru")
                    .Build();

                _logger.LogInformation("Voice services (Vosk, Whisper) initialized successfully. TTS using System.Speech.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize voice services");
                throw;
            }
        }, cancellationToken);
    }

    public void StartContinuousListening()
    {
        if (_waveIn != null) return; // Уже запущено

        _listeningCts = new CancellationTokenSource();
        _waveIn = new WaveInEvent
        {
            WaveFormat = new WaveFormat(16000, 16, 1) // 16kHz, 16-bit, mono для Vosk
        };

        _waveIn.DataAvailable += OnAudioDataAvailable;
        _waveIn.StartRecording();
        _logger.LogInformation("Continuous listening started.");
    }

    public void StopContinuousListening()
    {
        _waveIn?.StopRecording();
        _waveIn?.Dispose();
        _waveIn = null;
        _listeningCts?.Cancel();
        _listeningCts = null;
        _logger.LogInformation("Continuous listening stopped.");
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (IsMicMuted || _voskRecognizer == null) return;

        // Передаем аудио-чанк в Vosk
        if (_voskRecognizer.AcceptWaveform(e.Buffer, e.BytesRecorded))
        {
            // Vosk распознал полную фразу
            var result = _voskRecognizer.Result();
            var json = System.Text.Json.JsonDocument.Parse(result);
            if (json.RootElement.TryGetProperty("text", out var textElement))
            {
                var text = textElement.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _logger.LogInformation("Speech recognized: {Text}", text);
                    OnSpeechRecognized?.Invoke(text);
                }
            }
        }
    }

    private bool IsSilence(short[] buffer, out double rms, out int zcr)
    {
        double sum = 0;
        int crossings = 0;

        for (int i = 0; i < buffer.Length; i++)
        {
            double sample = buffer[i] / 32768.0;
            sum += sample * sample;

            if (i > 0 && ((buffer[i] >= 0 && buffer[i - 1] < 0) || (buffer[i] < 0 && buffer[i - 1] >= 0)))
            {
                crossings++;
            }
        }

        rms = Math.Sqrt(sum / buffer.Length);
        zcr = crossings;

        return rms < _settings.Voice.VadRmsThreshold && zcr < _settings.Voice.VadZeroCrossingThreshold;
    }

    public async Task<bool> CheckWakeWordAsync(short[] audioBuffer, CancellationToken cancellationToken)
    {
        if (IsMicMuted || _whisperProcessor == null) return false;

        using var memoryStream = new MemoryStream();
        using (var writer = new BinaryWriter(memoryStream))
        {
            foreach (var sample in audioBuffer)
            {
                writer.Write(sample);
            }
        }
        memoryStream.Position = 0;

        try
        {
            string text = "";
            await foreach (var segment in _whisperProcessor.ProcessAsync(memoryStream, cancellationToken))
            {
                text += segment.Text;
            }

            return text.ToLowerInvariant().Contains("юя") || text.ToLowerInvariant().Contains("юи") || text.ToLowerInvariant().Contains("yui");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Whisper wake-word check failed");
            return false;
        }
    }

    public async Task<string?> ListenAsync(CancellationToken cancellationToken)
    {
        if (IsMicMuted || _voskRecognizer == null) return null;
        await Task.Delay(100, cancellationToken);
        return null;
    }

    public async Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        if (IsAssistantMuted || string.IsNullOrWhiteSpace(text)) return;

        text = new string(text.Where(c => char.IsLetterOrDigit(c) || char.IsPunctuation(c) || char.IsWhiteSpace(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        await Task.Run(() =>
        {
            try
            {
                using var synthesizer = new System.Speech.Synthesis.SpeechSynthesizer();
                synthesizer.Rate = 0;
                synthesizer.Volume = 100;

                var ruVoice = synthesizer.GetInstalledVoices().FirstOrDefault(v => v.VoiceInfo.Culture.Name.StartsWith("ru"));
                if (ruVoice != null)
                {
                    synthesizer.SelectVoice(ruVoice.VoiceInfo.Name);
                }
                else
                {
                    _logger.LogWarning("Русский голос TTS не найден в системе. Используется голос по умолчанию.");
                }

                synthesizer.Speak(text);
                _logger.LogInformation("TTS (System.Speech) успешно отработал.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка при воспроизведении TTS через System.Speech");
            }
        }, cancellationToken);
    }

    public void MuteMicrophone(bool isMuted) => IsMicMuted = isMuted;
    public void MuteAssistant(bool isMuted) => IsAssistantMuted = isMuted;

    public void Dispose()
    {
        StopContinuousListening();
        _voskRecognizer?.Dispose();
        _voskModel?.Dispose();
        _whisperProcessor?.Dispose();
    }
}