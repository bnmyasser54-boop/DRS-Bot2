using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OasisManager.Shared.Protocol;

/// <summary>Error raised when the wire protocol is violated.</summary>
public sealed class ProtocolException : Exception
{
    public string Code { get; }

    public ProtocolException(string code, string message)
        : base(message)
    {
        Code = code;
    }
}

/// <summary>
/// Newline-delimited JSON framing over a duplex stream.
/// One reader and one writer may use this instance concurrently; writes are serialized.
/// </summary>
public sealed class NdjsonFramer
{
    private readonly Stream _stream;
    private readonly int _maxMessageBytes;
    private readonly byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public NdjsonFramer(Stream stream, int maxMessageBytes = ProtocolConstants.MaxMessageBytes)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (maxMessageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        _maxMessageBytes = maxMessageBytes;
    }

    public int MaxMessageBytes => _maxMessageBytes;

    /// <summary>
    /// Reads one newline-delimited UTF-8 line. Returns null at end of stream.
    /// Blank lines are ignored. Throws <see cref="ProtocolException"/> with
    /// <see cref="ErrorCodes.MessageTooLarge"/> when a frame exceeds the configured limit.
    /// </summary>
    public async ValueTask<string> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (_start < _end)
                {
                    var newlineIndex = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                    if (newlineIndex >= 0)
                    {
                        AppendChecked(line, _buffer, _start, newlineIndex - _start);
                        _start = newlineIndex + 1;
                        var text = DecodeLine(line);
                        if (text.Length == 0)
                            break; // blank line: start a new line
                        return text;
                    }

                    AppendChecked(line, _buffer, _start, _end - _start);
                    _start = _end;
                }

                var read = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    if (line.Length == 0)
                        return null;
                    var text = DecodeLine(line);
                    return text.Length == 0 ? null : text;
                }

                _start = 0;
                _end = read;
            }
        }
    }

    private void AppendChecked(MemoryStream line, byte[] buffer, int offset, int count)
    {
        if (line.Length + count > _maxMessageBytes)
            throw new ProtocolException(
                ErrorCodes.MessageTooLarge,
                $"Message exceeds the maximum size of {_maxMessageBytes} bytes.");
        line.Write(buffer, offset, count);
    }

    private static string DecodeLine(MemoryStream line)
    {
        var length = (int)line.Length;
        if (length == 0)
            return string.Empty;
        var buffer = line.GetBuffer();
        if (length > 0 && buffer[length - 1] == (byte)'\r')
            length--;
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>Writes one JSON line (terminated with '\n'). Writes are serialized per connection.</summary>
    public async ValueTask WriteLineAsync(string json, CancellationToken cancellationToken = default)
    {
        if (json == null)
            throw new ArgumentNullException(nameof(json));

        var payload = Encoding.UTF8.GetBytes(json);
        if (payload.Length > _maxMessageBytes)
            throw new ProtocolException(
                ErrorCodes.MessageTooLarge,
                $"Outgoing message exceeds the maximum size of {_maxMessageBytes} bytes.");

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frame = new byte[payload.Length + 1];
            Buffer.BlockCopy(payload, 0, frame, 0, payload.Length);
            frame[payload.Length] = (byte)'\n';
            await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
