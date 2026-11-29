using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>Bounds the decoded body even if an older peer ignores the page request.</summary>
internal sealed class TranscriptPageReadStream(Stream source) : Stream
{
    private int _remaining = TranscriptPage.MaxBytes;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // The extra byte distinguishes an exact-size response from an oversized response.
        var read = await source.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining + 1)], cancellationToken)
            .ConfigureAwait(false);
        _remaining -= read;
        if (_remaining < 0)
            throw new LimitExceededException();
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    internal sealed class LimitExceededException : Exception;
}
