namespace Tests.UnitTests.Shared.Privacy.Export;

/// <summary>
/// An output like an HTTP response: write-only, not seekable, and synchronous writes throw.
/// Keeps what was written unless <see cref="Discard"/> is set.
/// </summary>
internal sealed class AsyncOnlyOutputStream : Stream
{
    private readonly MemoryStream _written = new();

    /// <summary>When true, only <see cref="BytesWritten"/> is counted and nothing is kept.</summary>
    public bool Discard { get; init; }

    public long BytesWritten { get; private set; }
    public int AsyncWrites { get; private set; }
    public int Flushes { get; private set; }

    /// <summary>Called after every async write with the running total.</summary>
    public Action<long>? OnWrite { get; init; }

    public byte[] ToArray() => _written.ToArray();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new InvalidOperationException("Synchronous writes are not allowed.");

    public override void Write(ReadOnlySpan<byte> buffer) =>
        throw new InvalidOperationException("Synchronous writes are not allowed.");

    public override void Flush() =>
        throw new InvalidOperationException("Synchronous flushes are not allowed.");

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Discard)
        {
            await _written.WriteAsync(buffer, cancellationToken);
        }

        BytesWritten += buffer.Length;
        AsyncWrites++;
        OnWrite?.Invoke(BytesWritten);
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        Flushes++;
        return Task.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>A read-only stream of repeatable pseudo-random bytes that are generated as they are read.</summary>
internal sealed class GeneratedContentStream : Stream
{
    private readonly long _length;
    private readonly Random _random;
    private long _position;

    public GeneratedContentStream(long length, int seed = 42)
    {
        _length = length;
        _random = new Random(seed);
    }

    /// <summary>Bytes handed out so far.</summary>
    public long BytesRead => _position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = (int)Math.Min(buffer.Length, _length - _position);
        if (count <= 0)
        {
            return 0;
        }

        _random.NextBytes(buffer[..count]);
        _position += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer, offset, count));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A clock fixed at one time.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
