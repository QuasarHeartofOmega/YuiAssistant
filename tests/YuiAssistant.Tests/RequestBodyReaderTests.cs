using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using YuiAssistant.Core.GameControl;

namespace YuiAssistant.Tests;

/// <summary>P1.4 п.4: ограниченное чтение тела запроса. Тесты добавлены, но НЕ запускались.</summary>
public sealed class RequestBodyReaderTests
{
    private static Stream Body(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task SmallBody_Reads()
    {
        var text = await RequestBodyReader.ReadLimitedAsync(Body("{\"a\":1}"), Encoding.UTF8, 1024, CancellationToken.None);
        Assert.Equal("{\"a\":1}", text);
    }

    [Fact]
    public async Task ExactLimit_Reads()
    {
        var text = await RequestBodyReader.ReadLimitedAsync(Body("12345"), Encoding.UTF8, 5, CancellationToken.None);
        Assert.Equal("12345", text);
    }

    [Fact]
    public async Task OverLimit_Throws()
    {
        await Assert.ThrowsAsync<RequestTooLargeException>(() =>
            RequestBodyReader.ReadLimitedAsync(Body("123456"), Encoding.UTF8, 5, CancellationToken.None));
    }

    [Fact]
    public async Task EmptyBody_ReturnsEmpty()
    {
        var text = await RequestBodyReader.ReadLimitedAsync(Body(""), Encoding.UTF8, 1024, CancellationToken.None);
        Assert.Equal("", text);
    }
}
