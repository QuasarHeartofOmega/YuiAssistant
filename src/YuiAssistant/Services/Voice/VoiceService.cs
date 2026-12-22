using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.Wave;
using SherpaOnnx;
using Vosk;
using Whisper.net;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;
using YuiAssistant.Core.Voice;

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

    // Piper TTS через sherpa-onnx (PLAN.md, п.4). null — модель недоступна,
    // синтез идёт через System.Speech (честный fallback с предупреждением в логе).
    private OfflineTts? _piperTts;
    private readonly SemaphoreSlim _ttsGate = new(1, 1);
    // P1.4 п.3: гистерезис порога wake-word (активация по N подряд, удержание после последнего).
    private readonly WakeWordHysteresis _wakeHysteresis;

    public bool IsMicMuted { get; private set; }
    public bool IsAssistantMuted { get; private set; }

    public event Action<string>? OnSpeechRecognized;

    public VoiceService(IOptions<AppSettings> settings, ILogger<VoiceService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
        _wakeHysteresis = new WakeWordHysteresis(_settings.Voice.WakeWordActivateHits, _settings.Voice.WakeWordReleaseMs);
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

                InitializePiperTts();

                _logger.LogInformation("Voice services (Vosk, Whisper) initialized successfully. TTS: {TtsEngine}",
                    _piperTts != null ? "Piper (sherpa-onnx)" : "System.Speech (fallback)");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize voice services");
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Инициализация Piper VITS (ru_RU-denis) через sherpa-onnx.
    /// Голос фонемный: для русского обязательна папка espeak-ng-data рядом с model.onnx
    /// (см. docs/MODELS.md). Без неё или при любой ошибке — fallback на System.Speech.
    /// </summary>
    private void InitializePiperTts()
    {
        try
        {
            var dir = _settings.Voice.SherpaTtsModelPath;
            var modelPath = Path.Combine(dir, "model.onnx");
            var tokensPath = Path.Combine(dir, "tokens.txt");
            var dataDir = Path.Combine(dir, "espeak-ng-data");

            if (!File.Exists(modelPath) || !File.Exists(tokensPath))
            {
                _logger.LogWarning(
                    "Piper TTS: модель не найдена в {Dir} (нужны model.onnx и tokens.txt). TTS через System.Speech.", dir);
                return;
            }

            if (!Directory.Exists(dataDir))
            {
                // P1.4 п.1: авто-докачка espeak-ng-data при первом старте; fallback только при неудаче.
                var ok = PiperDataProvisioner.EnsureAsync(dir, _settings.Voice.PiperDataUrl,
                    _settings.Voice.PiperDataAutoDownload, _logger, CancellationToken.None).GetAwaiter().GetResult();
                if (!ok)
                {
                    _logger.LogWarning(
                        "Piper TTS: в {Dir} нет espeak-ng-data и авто-докачка не удалась — фонемизация русского невозможна. TTS через System.Speech.", dir);
                    return;
                }
            }

            var config = new OfflineTtsConfig();
            config.Model.Vits.Model = modelPath;
            config.Model.Vits.Tokens = tokensPath;
            config.Model.Vits.DataDir = dataDir;
            config.Model.NumThreads = 2;
            config.Model.Provider = "cpu";
            config.Model.Debug = 0;
            config.MaxNumSentences = 2;

            _piperTts = new OfflineTts(config);
            _logger.LogInformation("Piper TTS (sherpa-onnx) инициализирован: {Dir}, sampleRate={Rate} Hz, speakers={Speakers}",
                dir, _piperTts.SampleRate, _piperTts.NumSpeakers);
        }
        catch (Exception ex)
        {
            try { _piperTts?.Dispose(); } catch { }
            _piperTts = null;
            _logger.LogWarning(ex, "Piper TTS недоступен — fallback на System.Speech.");
        }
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

            var lower = text.ToLowerInvariant();
            var detected = lower.Contains("юя") || lower.Contains("юи") || lower.Contains("yui");
            // P1.4 п.3: гистерезис — одиночный ложный кадр не активирует, активация не дрожит.
            return _wakeHysteresis.Register(detected, DateTime.UtcNow);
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

        // Сериализуем синтез: OfflineTts.Generate не потокобезопасен.
        // P1.4 п.3: простой AEC — мьютим микрофон до окончания воспроизведения.
        // Без этого RMS/VAD постоянно срабатывают на собственный голос ассистента.
        var pauseMic = _settings.Voice.PauseMicDuringTts && !IsMicMuted;
        if (pauseMic) MuteMicrophone(true);
        await _ttsGate.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                if (_piperTts != null)
                {
                    try
                    {
                        SpeakWithPiper(text, cancellationToken);
                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Piper TTS не справился — fallback на System.Speech.");
                    }
                }

                SpeakWithSystemSpeech(text);
            }, cancellationToken);
        }
        finally
        {
            _ttsGate.Release();
            if (pauseMic) MuteMicrophone(false);
        }
    }

    /// <summary>Синтез Piper VITS + воспроизведение через NAudio (float32 → PCM16).</summary>
    private void SpeakWithPiper(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var audio = _piperTts!.Generate(text, (float)_settings.Voice.TtsSpeed, 0);
        try
        {
            var samples = audio.Samples;
            if (samples.Length == 0) return;
            ct.ThrowIfCancellationRequested();

            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                var s = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
                pcm[i * 2] = (byte)(s & 0xFF);
                pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }

            using var ms = new MemoryStream(pcm, writable: false);
            using var waveStream = new RawSourceWaveStream(ms, new WaveFormat(audio.SampleRate, 16, 1));
            using var output = new WaveOutEvent();
            output.Init(waveStream);
            output.Play();

            while (output.PlaybackState == PlaybackState.Playing)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(40);
            }
            output.Stop();

            _logger.LogInformation("TTS (Piper / sherpa-onnx) успешно отработал.");
        }
        finally
        {
            audio.Dispose();
        }
    }

    /// <summary>Fallback: системный синтезатор Windows (роботизированный голос).</summary>
    private void SpeakWithSystemSpeech(string text)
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
    }

    public void MuteMicrophone(bool isMuted) => IsMicMuted = isMuted;
    public void MuteAssistant(bool isMuted) => IsAssistantMuted = isMuted;

    public void Dispose()
    {
        StopContinuousListening();
        _voskRecognizer?.Dispose();
        _voskModel?.Dispose();
        _whisperProcessor?.Dispose();
        _piperTts?.Dispose();
        _ttsGate.Dispose();
    }
}
