using System.Buffers;

namespace Wallet.Utils;

public sealed class ChunkStream(Func<ReadOnlyMemory<byte>, CancellationToken, Task> send) : Stream
{
    private const int ChunkSize = 64 * 1024;

    private readonly ArrayBufferWriter<byte> _pending = new(ChunkSize);

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer) => _pending.Write(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        _pending.Write(buffer.Span);
        if (_pending.WrittenCount >= ChunkSize) await SendPendingAsync(cancellationToken);
    }

    public async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        if (_pending.WrittenCount == 0) return;
        await send(_pending.WrittenMemory, cancellationToken);
        _pending.ResetWrittenCount();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
