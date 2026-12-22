using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace YuiAssistant.Core.Voice;

/// <summary>
/// P1.4 п.1: espeak-ng-data для фонемизации русского Piper. В репозитории есть model.onnx/tokens.txt,
/// но нет каталога espeak-ng-data — без него модель не работает. Авто-докачка при первом старте:
/// скачивается архив piper и извлекается только espeak-ng-data. Fallback на System.Speech —
/// только если докачка выключена или не удалась (а не перманентно).
/// </summary>
public static class PiperDataProvisioner
{
    /// <summary>Официальный архив piper (Windows) содержит каталог espeak-ng-data/.</summary>
    public const string DefaultDataUrl = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";

    public static async Task<bool> EnsureAsync(string modelDir, string dataUrl, bool autoDownload, ILogger logger, CancellationToken ct)
    {
        var dataDir = Path.Combine(modelDir, "espeak-ng-data");
        if (Directory.Exists(dataDir)) return true;

        if (!autoDownload)
        {
            logger.LogWarning("Piper TTS: нет espeak-ng-data в {Dir}, авто-докачка выключена (Voice:PiperDataAutoDownload=false).", dataDir);
            return false;
        }

        var url = string.IsNullOrWhiteSpace(dataUrl) ? DefaultDataUrl : dataUrl;
        var tmpZip = Path.Combine(Path.GetTempPath(), "piper-data-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            Directory.CreateDirectory(modelDir);
            logger.LogInformation("Piper TTS: докачка espeak-ng-data из {Url}", url);
            using (var http = new HttpClient())
            {
                http.Timeout = TimeSpan.FromMinutes(5);
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(tmpZip);
                await resp.Content.CopyToAsync(fs, ct);
            }

            ExtractEspeakData(tmpZip, dataDir);
            var ok = Directory.Exists(dataDir);
            if (ok) logger.LogInformation("Piper TTS: espeak-ng-data докачан в {Dir}", dataDir);
            else logger.LogWarning("Piper TTS: в архиве нет espeak-ng-data — fallback на System.Speech.");
            return ok;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Piper TTS: не удалось докачать espeak-ng-data — fallback на System.Speech.");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private static void ExtractEspeakData(string zipPath, string dataDir)
    {
        const string prefix = "espeak-ng-data/";
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var idx = name.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var rel = name.Substring(idx + prefix.Length);
            if (string.IsNullOrEmpty(rel) || rel.Contains("..")) continue;
            var target = Path.Combine(dataDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (name.EndsWith("/"))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }
}
