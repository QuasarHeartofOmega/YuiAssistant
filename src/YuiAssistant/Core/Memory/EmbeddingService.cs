using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Memory;

/// <summary>
/// PLAN.md п.10: локальная embedding-модель (multilingual-e5-small GGUF) через LLamaSharp.
/// Ленивая загрузка при первом обращении, CPU-инференс, чтобы не конкурировать за VRAM
/// с chat/game-мозгом. Без модели сервис возвращает null — MemoryService использует
/// поиск по ключевым словам, приложение не падает.
/// </summary>
public sealed class EmbeddingService : IEmbeddingService
{
    private readonly AppSettings _settings;
    private readonly ILogger<EmbeddingService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LLamaWeights? _weights;
    private LLamaEmbedder? _embedder;
    private bool _disabled;
    private bool _warned;

    public string ModelId => _settings.Memory.EmbeddingModelPath;

    public EmbeddingService(IOptions<AppSettings> settings, ILogger<EmbeddingService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<float[]?> EmbedAsync(string text, bool isQuery, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) || !_settings.Memory.EnableSemanticSearch)
            return null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false))
                return null;

            var prefix = isQuery
                ? _settings.Memory.EmbeddingQueryPrefix
                : _settings.Memory.EmbeddingPassagePrefix;

            var input = prefix + text.Trim();
            var vectors = await _embedder!.GetEmbeddings(input, cancellationToken).ConfigureAwait(false);
            return vectors.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DisableOnce(ex, "Ошибка эмбеддинга — семантический поиск отключён до перезапуска");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Вызывается под _gate. true = эмбеддер готов.</summary>
    private async Task<bool> EnsureLoadedAsync(CancellationToken ct)
    {
        if (_embedder != null) return true;
        if (_disabled) return false;

        var path = ResolvePath(_settings.Memory.EmbeddingModelPath);
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            DisableOnce(null,
                $"Модель эмбеддингов не найдена или пуста: {path}. " +
                "Семантический поиск памяти работает в fallback-режиме по ключевым словам. " +
                "Скачайте multilingual-e5-small-q4_k.gguf (см. docs/MODELS.md).");
            return false;
        }

        try
        {
            var m = _settings.Memory;
            var parameters = new ModelParams(path)
            {
                ContextSize = (uint)Math.Max(128, m.EmbeddingContextSize),
                BatchSize = (uint)Math.Max(32, m.EmbeddingBatchSize),
                UBatchSize = (uint)Math.Max(32, m.EmbeddingBatchSize),
                GpuLayerCount = 0, // embedding-модель маленькая; CPU бережёт VRAM для LLM
                Embeddings = true,
                PoolingType = LLama.Native.LLamaPoolingType.Mean,
                Threads = _settings.Hardware.Threads > 0
                    ? _settings.Hardware.Threads
                    : Math.Max(1, Environment.ProcessorCount / 2)
            };

            _weights = await Task.Run(() => LLamaWeights.LoadFromFile(parameters), ct).ConfigureAwait(false);
            _embedder = new LLamaEmbedder(_weights, parameters, _logger);
            _logger.LogInformation("Embedding-модель загружена: {Path}, dim={Dim}", path, _embedder.EmbeddingSize);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            try { _embedder?.Dispose(); } catch { }
            try { _weights?.Dispose(); } catch { }
            _embedder = null;
            _weights = null;
            DisableOnce(ex, "Не удалось загрузить embedding-модель");
            return false;
        }
    }

    private void DisableOnce(Exception? ex, string message)
    {
        _disabled = true;
        if (_warned) return;
        _warned = true;
        if (ex != null) _logger.LogWarning(ex, "{Message}", message);
        else _logger.LogWarning("{Message}", message);
    }

    private static string ResolvePath(string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);

    public void Dispose()
    {
        try { _embedder?.Dispose(); } catch { }
        try { _weights?.Dispose(); } catch { }
        _gate.Dispose();
    }
}
