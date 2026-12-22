using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace YuiAssistant.Core.GameControl;

/// <summary>P1.4 п.4: тело запроса больше лимита JSON.</summary>
public sealed class RequestTooLargeException : Exception
{
    public RequestTooLargeException(long limitBytes) : base($"request body exceeds {limitBytes} bytes limit") { }
}

/// <summary>P1.4 п.4: чтение тела запроса не уложилось в таймаут.</summary>
public sealed class RequestReadTimeoutException : Exception
{
    public RequestReadTimeoutException(int timeoutMs) : base($"request body read timed out after {timeoutMs} ms") { }
}

/// <summary>
/// P1.4 п.4: ограниченное чтение тела запроса. Читает чанками, не превышая maxBytes
/// (защита от гигантского JSON/медленного клиента). Выделено в чистый метод — покрыто тестами.
/// </summary>
public static class RequestBodyReader
{
    public static async Task<string> ReadLimitedAsync(Stream stream, Encoding encoding, int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) maxBytes = 1_048_576;
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new RequestTooLargeException(maxBytes);
            ms.Write(buffer, 0, read);
        }
        return encoding.GetString(ms.ToArray());
    }
}
