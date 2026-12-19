using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using Xunit;

namespace OasisManager.Tests;

public class NdjsonFramerTests
{
    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Reads_multiple_frames_from_one_chunk()
    {
        var framer = new NdjsonFramer(Bytes("{\"a\":1}\n{\"b\":2}\n"));
        Assert.Equal("{\"a\":1}", await framer.ReadLineAsync());
        Assert.Equal("{\"b\":2}", await framer.ReadLineAsync());
        Assert.Null(await framer.ReadLineAsync());
    }

    [Fact]
    public async Task Handles_crlf_blank_lines_and_final_line_without_newline()
    {
        var framer = new NdjsonFramer(Bytes("\r\n{\"a\":1}\r\n\n{\"b\":2}"));
        Assert.Equal("{\"a\":1}", await framer.ReadLineAsync());
        Assert.Equal("{\"b\":2}", await framer.ReadLineAsync());
        Assert.Null(await framer.ReadLineAsync());
    }

    [Fact]
    public async Task Reads_frames_split_across_many_small_reads()
    {
        var json = "{\"text\":\"" + new string('x', 20000) + "\"}";
        var bytes = Encoding.UTF8.GetBytes(json + "\n" + "{\"next\":true}\n");
        using var source = new TrickleStream(bytes, 7);
        var framer = new NdjsonFramer(source);
        Assert.Equal(json, await framer.ReadLineAsync());
        Assert.Equal("{\"next\":true}", await framer.ReadLineAsync());
        Assert.Null(await framer.ReadLineAsync());
    }

    [Fact]
    public async Task Oversized_frame_throws_message_too_large()
    {
        var framer = new NdjsonFramer(Bytes("{\"big\":\"" + new string('a', 500) + "\"}\n"), maxMessageBytes: 100);
        var ex = await Assert.ThrowsAsync<ProtocolException>(async () => await framer.ReadLineAsync());
        Assert.Equal(ErrorCodes.MessageTooLarge, ex.Code);
    }

    [Fact]
    public async Task Oversized_frame_without_newline_is_rejected_before_unbounded_growth()
    {
        using var source = new EndlessStream();
        var framer = new NdjsonFramer(source, maxMessageBytes: 1024);
        var ex = await Assert.ThrowsAsync<ProtocolException>(async () => await framer.ReadLineAsync());
        Assert.Equal(ErrorCodes.MessageTooLarge, ex.Code);
    }

    [Fact]
    public async Task Write_appends_newline_and_serializes_concurrent_writes()
    {
        using var sink = new MemoryStream();
        var framer = new NdjsonFramer(sink);
        await Task.WhenAll(
            framer.WriteLineAsync("{\"n\":1}").AsTask(),
            framer.WriteLineAsync("{\"n\":2}").AsTask(),
            framer.WriteLineAsync("{\"n\":3}").AsTask());
        var text = Encoding.UTF8.GetString(sink.ToArray());
        Assert.EndsWith("\n", text);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("{\"n\":1}", lines);
        Assert.Contains("{\"n\":2}", lines);
        Assert.Contains("{\"n\":3}", lines);
    }

    [Fact]
    public async Task Write_rejects_oversized_frame()
    {
        using var sink = new MemoryStream();
        var framer = new NdjsonFramer(sink, maxMessageBytes: 8);
        var ex = await Assert.ThrowsAsync<ProtocolException>(async () => await framer.WriteLineAsync("0123456789").AsTask());
        Assert.Equal(ErrorCodes.MessageTooLarge, ex.Code);
    }

    [Fact]
    public async Task End_of_empty_stream_returns_null()
    {
        var framer = new NdjsonFramer(new MemoryStream());
        Assert.Null(await framer.ReadLineAsync());
    }

    private sealed class TrickleStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _position;

        public TrickleStream(byte[] data, int maxChunk)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var take = Math.Min(Math.Min(buffer.Length, _maxChunk), _data.Length - _position);
            if (take <= 0) return 0;
            _data.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'a', offset, count);
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill((byte)'a');
            return new ValueTask<int>(buffer.Length);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
