namespace Tunnelite.Sdk;

public readonly record struct HttpHeader(string Name, string Value);

/// <summary>A finished HTTP exchange observed by the desktop. Bodies are prefixes, not the full stream.</summary>
public sealed class HttpExchange
{
    public const int BodyCap = 65536;

    public required string Method { get; init; }
    public required string Path { get; init; }
    public int Status { get; init; }
    public IReadOnlyList<HttpHeader> RequestHeaders { get; init; } = [];
    public IReadOnlyList<HttpHeader> ResponseHeaders { get; init; } = [];
    public byte[] RequestBody { get; init; } = [];
    public byte[] ResponseBody { get; init; } = [];
    public bool RequestBodyTruncated { get; init; }
    public bool ResponseBodyTruncated { get; init; }
}
