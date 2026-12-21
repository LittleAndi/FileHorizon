namespace FileHorizon.Application.Infrastructure.Processing;

/// <summary>
/// Wraps a remote read stream so the connection that produced it is closed when the stream is disposed.
/// The orchestrator disposes the source stream before it deletes the source file, so the connection is
/// released first.
/// </summary>
internal sealed class ClientBoundStream(Stream inner, IAsyncDisposable client) : Stream
{
    private readonly Stream _inner = inner;
    private readonly IAsyncDisposable _client = client;
    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _inner.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => _inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    private int _disposed;

    protected override void Dispose(bool disposing)
    {
        // The orchestrator disposes the stream more than once; the connection must close exactly once.
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _inner.Dispose(); } finally { _client.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        base.Dispose(disposing);
    }
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { await _inner.DisposeAsync().ConfigureAwait(false); } finally { await _client.DisposeAsync().ConfigureAwait(false); }
        }
        GC.SuppressFinalize(this);
    }
}
