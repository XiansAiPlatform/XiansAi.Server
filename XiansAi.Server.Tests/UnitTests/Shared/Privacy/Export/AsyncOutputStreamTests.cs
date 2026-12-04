using Shared.Services.Privacy.Export;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy.Export;

public class AsyncOutputStreamTests
{
    private readonly AsyncOnlyOutputStream _output = new();

    [Fact]
    public void Rejects_a_missing_or_read_only_output()
    {
        Assert.Throws<ArgumentNullException>(() => new AsyncOutputStream(null!));
        Assert.Throws<ArgumentException>(() => new AsyncOutputStream(new MemoryStream([], writable: false)));
    }

    [Fact]
    public void Is_write_only_and_not_seekable()
    {
        var stream = new AsyncOutputStream(_output);

        Assert.True(stream.CanWrite);
        Assert.False(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.Throws<NotSupportedException>(() => stream.Length);
        Assert.Throws<NotSupportedException>(() => stream.Position = 1);
        Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
    }

    [Fact]
    public async Task Async_writes_go_straight_to_the_output()
    {
        var stream = new AsyncOutputStream(_output);

        await stream.WriteAsync("abc"u8.ToArray());

        Assert.Equal("abc"u8.ToArray(), _output.ToArray());
        Assert.Equal(0, stream.PendingBytes);
    }

    [Fact]
    public async Task Synchronous_writes_are_buffered_and_sent_before_the_next_async_write()
    {
        var stream = new AsyncOutputStream(_output);

        stream.Write("ab"u8);
        stream.Write("cd"u8.ToArray(), 0, 2);

        Assert.Equal(4, stream.PendingBytes);
        Assert.Empty(_output.ToArray());

        await stream.WriteAsync("ef"u8.ToArray());

        Assert.Equal("abcdef"u8.ToArray(), _output.ToArray());
        Assert.Equal(0, stream.PendingBytes);
    }

    [Fact]
    public async Task FlushAsync_sends_buffered_bytes_and_flushes_the_output()
    {
        var stream = new AsyncOutputStream(_output);
        stream.Write("xyz"u8);

        await stream.FlushAsync(CancellationToken.None);

        Assert.Equal("xyz"u8.ToArray(), _output.ToArray());
        Assert.Equal(0, stream.PendingBytes);
        Assert.Equal(1, _output.Flushes);
    }

    [Fact]
    public void Synchronous_flush_does_nothing_and_never_touches_the_output()
    {
        var stream = new AsyncOutputStream(_output);
        stream.Write("a"u8);

        stream.Flush();

        Assert.Equal(1, stream.PendingBytes);
        Assert.Empty(_output.ToArray());
    }

    [Fact]
    public void Position_counts_every_byte_written()
    {
        var stream = new AsyncOutputStream(_output);

        stream.Write("abc"u8);
        stream.WriteAsync("de"u8.ToArray()).AsTask().GetAwaiter().GetResult();

        Assert.Equal(5, stream.Position);
    }

    [Fact]
    public async Task Empty_writes_do_nothing()
    {
        var stream = new AsyncOutputStream(_output);

        stream.Write(ReadOnlySpan<byte>.Empty);
        await stream.WriteAsync(ReadOnlyMemory<byte>.Empty);

        Assert.Equal(0, stream.PendingBytes);
        Assert.Equal(0, _output.AsyncWrites);
    }

    [Fact]
    public void Synchronous_writes_beyond_the_buffer_limit_throw()
    {
        var stream = new AsyncOutputStream(_output);
        stream.Write(new byte[AsyncOutputStream.MaxPendingBytes]);

        Assert.Throws<InvalidOperationException>(() => stream.Write(new byte[1]));
        Assert.Equal(AsyncOutputStream.MaxPendingBytes, stream.PendingBytes);
    }

    [Fact]
    public async Task The_buffer_grows_and_keeps_bytes_in_order()
    {
        var stream = new AsyncOutputStream(_output);
        var expected = new byte[20_000];
        new Random(1).NextBytes(expected);

        for (var offset = 0; offset < expected.Length; offset += 1_000)
        {
            stream.Write(expected, offset, 1_000);
        }

        await stream.FlushAsync(CancellationToken.None);

        Assert.Equal(expected, _output.ToArray());
    }

    [Fact]
    public async Task Disposing_does_not_dispose_the_output()
    {
        var output = new MemoryStream();
        var stream = new AsyncOutputStream(output);

        await stream.DisposeAsync();

        Assert.True(output.CanWrite);
    }
}
