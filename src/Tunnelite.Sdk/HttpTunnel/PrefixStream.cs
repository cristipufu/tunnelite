namespace Tunnelite.Sdk;

/// <summary>Forwards every byte and keeps up to the first <paramref name="limit"/> bytes for a local inspector.</summary>
internal sealed class PrefixStream(Stream inner, int limit) : Stream
{
    private MemoryStream? _prefix;

    public bool Truncated { get; private set; }
    public byte[] Copy() => _prefix?.ToArray() ?? [];

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Remember(buffer.AsSpan(offset, read));
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Remember(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Remember(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var stored = (int)(_prefix?.Length ?? 0);
        if (stored >= limit) { Truncated = true; return; }
        var take = Math.Min(limit - stored, data.Length);
        _prefix ??= new MemoryStream(Math.Min(limit, Math.Max(take, 256)));
        _prefix.Write(data[..take]);
        if (take < data.Length) Truncated = true;
    }
}
