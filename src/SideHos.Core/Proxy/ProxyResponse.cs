using System.Text;

namespace SideHos.Core.Proxy;

/// <summary>Result of a proxied upstream fetch, ready to be written to the local HTTP response.</summary>
public sealed class ProxyResponse : IDisposable
{
    private readonly IDisposable? _owner;

    public ProxyResponse(
        int statusCode,
        string? contentType,
        long? contentLength,
        IReadOnlyDictionary<string, string> headers,
        Stream? body,
        IDisposable? owner = null)
    {
        StatusCode = statusCode;
        ContentType = contentType;
        ContentLength = contentLength;
        Headers = headers;
        Body = body;
        _owner = owner;
    }

    public int StatusCode { get; }
    public string? ContentType { get; }
    public long? ContentLength { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public Stream? Body { get; }

    public static ProxyResponse FromBytes(
        int statusCode,
        string? contentType,
        byte[] bytes,
        IReadOnlyDictionary<string, string>? headers = null)
        => new(statusCode, contentType, bytes.Length, headers ?? new Dictionary<string, string>(), new MemoryStream(bytes, writable: false));

    public static ProxyResponse Text(int statusCode, string message)
        => FromBytes(statusCode, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message));

    public void Dispose()
    {
        Body?.Dispose();
        _owner?.Dispose();
    }
}
