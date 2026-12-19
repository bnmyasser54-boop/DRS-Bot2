using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OasisManager.Shared.Protocol;

/// <summary>Server-side contract implemented by the Bridge plugin.</summary>
public interface IBridgeHandler
{
    BridgeIdentity GetIdentity();

    Task<BridgeOperationResult> HandleAsync(
        string operation,
        JsonElement? payload,
        CancellationToken cancellationToken);
}

public sealed class BridgeIdentity
{
    public int ProcessId { get; set; }
    public string Profile { get; set; }
    public string BridgeVersion { get; set; }
    public string BotVersion { get; set; }
    public string UserRoot { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public string[] Capabilities { get; set; } = Array.Empty<string>();
}

public sealed class BridgeOperationResult
{
    public bool Ok { get; set; }
    public object Payload { get; set; }
    public ProtocolError Error { get; set; }

    public static BridgeOperationResult Success(object payload = null) =>
        new() { Ok = true, Payload = payload };

    public static BridgeOperationResult Failure(string code, string message) =>
        new() { Ok = false, Error = new ProtocolError(code, message) };
}

/// <summary>
/// One Bridge connection. Handles hello/auth, request dispatch with correlation ids, and event
/// delivery. Transport-agnostic: works over a named pipe or any duplex stream, which also makes it
/// testable without OasisBot.
/// </summary>
public sealed class BridgeServerSession : IAsyncDisposable
{
    private static long _nextSessionNumber;
    private readonly Stream _stream;
    private readonly string _expectedToken;
    private readonly IBridgeHandler _handler;
    private readonly NdjsonFramer _framer;
    private readonly Channel<object> _outbound;
    private readonly CancellationTokenSource _abort = new();
    private readonly Action<string> _log;
    private long _sequence;
    private int _authenticated;
    private int _started;

    public BridgeServerSession(
        Stream stream,
        string expectedToken,
        IBridgeHandler handler,
        Action<string> log = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _expectedToken = expectedToken ?? throw new ArgumentNullException(nameof(expectedToken));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _log = log;
        _framer = new NdjsonFramer(stream);
        _outbound = Channel.CreateUnbounded<object>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        SessionId = Interlocked.Increment(ref _nextSessionNumber).ToString("x8");
    }

    public string SessionId { get; }

    public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

    /// <summary>Raised once when the session ends. The string is a short reason (never a token).</summary>
    public event Action<BridgeServerSession, string> Closed;

    /// <summary>Queues a server event for this authenticated client. Thread-safe.</summary>
    public bool PublishEvent(string eventName, object payload = null)
    {
        if (!IsAuthenticated)
            return false;

        var message = new EventMessage
        {
            Event = eventName,
            Sequence = Interlocked.Increment(ref _sequence),
            TimestampUtc = DateTimeOffset.UtcNow,
            Payload = ProtocolJson.ToElement(payload),
        };
        return _outbound.Writer.TryWrite(message);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            throw new InvalidOperationException("Session already started.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
        var token = linked.Token;
        Task writerTask = null;
        var reason = "closed";

        try
        {
            // ---- Handshake with a bounded timeout ----
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));

            string firstLine;
            try
            {
                firstLine = await _framer.ReadLineAsync(handshakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                reason = "handshake timeout";
                await SendHandshakeRejectionAsync(ErrorCodes.Timeout, "Handshake timed out.").ConfigureAwait(false);
                return;
            }
            catch (ProtocolException ex)
            {
                reason = "handshake protocol error";
                await SendHandshakeRejectionAsync(ex.Code, ex.Message).ConfigureAwait(false);
                return;
            }

            if (firstLine == null)
            {
                reason = "client disconnected before handshake";
                return;
            }

            HelloMessage hello;
            try
            {
                hello = ProtocolJson.Deserialize<HelloMessage>(firstLine);
            }
            catch (JsonException)
            {
                reason = "malformed hello";
                await SendHandshakeRejectionAsync(ErrorCodes.InvalidRequest, "Malformed hello message.").ConfigureAwait(false);
                return;
            }

            if (hello == null || !string.Equals(hello.Type, MessageTypes.Hello, StringComparison.Ordinal))
            {
                reason = "expected hello";
                await SendHandshakeRejectionAsync(ErrorCodes.InvalidRequest, "First message must be a hello.").ConfigureAwait(false);
                return;
            }

            if (hello.Protocol != ProtocolConstants.Version)
            {
                reason = "protocol mismatch";
                await SendHandshakeRejectionAsync(
                        ErrorCodes.ProtocolMismatch,
                        $"Unsupported protocol version {hello.Protocol}; expected {ProtocolConstants.Version}.")
                    .ConfigureAwait(false);
                return;
            }

            if (!TokensMatch(hello.Token, _expectedToken))
            {
                reason = "unauthorized";
                _log?.Invoke("bridge handshake rejected: invalid token");
                await SendHandshakeRejectionAsync(ErrorCodes.Unauthorized, "Authentication failed.").ConfigureAwait(false);
                return;
            }

            var identity = _handler.GetIdentity() ?? new BridgeIdentity();
            var handshake = new HandshakeMessage
            {
                Ok = true,
                Protocol = ProtocolConstants.Version,
                ProcessId = identity.ProcessId,
                Profile = identity.Profile,
                BridgeVersion = identity.BridgeVersion,
                BotVersion = identity.BotVersion,
                UserRoot = identity.UserRoot,
                StartedAtUtc = identity.StartedAtUtc,
                Capabilities = identity.Capabilities ?? Array.Empty<string>(),
            };

            await _framer.WriteLineAsync(ProtocolJson.Serialize(handshake), token).ConfigureAwait(false);

            Volatile.Write(ref _authenticated, 1);
            _log?.Invoke($"bridge client authenticated (session {SessionId})");
            writerTask = Task.Run(() => WriterLoopAsync(token), CancellationToken.None);

            // ---- Request loop ----
            while (!token.IsCancellationRequested)
            {
                string line;
                try
                {
                    line = await _framer.ReadLineAsync(token).ConfigureAwait(false);
                }
                catch (ProtocolException ex)
                {
                    EnqueueResponse(null, false, null, new ProtocolError(ex.Code, ex.Message));
                    reason = "protocol error: " + ex.Code;
                    break;
                }

                if (line == null)
                {
                    reason = "client disconnected";
                    break;
                }

                await HandleLineAsync(line, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
        }
        catch (IOException)
        {
            reason = "connection closed";
        }
        catch (ObjectDisposedException)
        {
            reason = "connection disposed";
        }
        catch (Exception ex)
        {
            reason = "session error: " + ex.GetType().Name;
            _log?.Invoke($"bridge session error: {ex.GetType().Name}");
        }
        finally
        {
            _outbound.Writer.TryComplete();
            if (writerTask != null)
            {
                try
                {
                    await writerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch
                {
                    _abort.Cancel();
                }
            }

            _authenticated = 0;
            try
            {
                Closed?.Invoke(this, reason);
            }
            catch
            {
                // Never let a callback break cleanup.
            }
        }
    }

    private async Task SendHandshakeRejectionAsync(string code, string message)
    {
        var rejection = new HandshakeMessage
        {
            Ok = false,
            Protocol = ProtocolConstants.Version,
            Error = new ProtocolError(code, message),
        };
        try
        {
            await _framer.WriteLineAsync(ProtocolJson.Serialize(rejection), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transport failures during rejection.
        }
    }

    private async Task HandleLineAsync(string line, CancellationToken token)
    {
        RequestMessage request;
        try
        {
            request = ProtocolJson.Deserialize<RequestMessage>(line);
        }
        catch (JsonException)
        {
            EnqueueResponse(null, false, null, new ProtocolError(ErrorCodes.InvalidRequest, "Malformed request."));
            return;
        }

        if (request == null || !string.Equals(request.Type, MessageTypes.Request, StringComparison.Ordinal))
        {
            EnqueueResponse(request?.Id, false, null, new ProtocolError(ErrorCodes.InvalidRequest, "Expected a request message."));
            return;
        }

        var id = request.Id;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            EnqueueResponse(id, false, null, new ProtocolError(ErrorCodes.InvalidRequest, "Request id is required."));
            return;
        }

        if (!Operations.IsAllowed(request.Op))
        {
            EnqueueResponse(id, false, null, new ProtocolError(ErrorCodes.UnsupportedOperation, "Unsupported operation."));
            return;
        }

        try
        {
            var result = await _handler.HandleAsync(request.Op, request.Payload, token).ConfigureAwait(false);
            if (result == null)
            {
                EnqueueResponse(id, false, null, new ProtocolError(ErrorCodes.InternalError, "Operation returned no result."));
                return;
            }

            EnqueueResponse(id, result.Ok, result.Ok ? result.Payload : null, result.Error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException)
        {
            EnqueueResponse(id, false, null, new ProtocolError(ErrorCodes.InvalidPayload, "Payload is not valid for this operation."));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"bridge operation {request.Op} failed: {ex.GetType().Name}");
            EnqueueResponse(id, false, null, new ProtocolError(ErrorCodes.InternalError, "Operation failed inside the bot."));
        }
    }

    private void EnqueueResponse(string id, bool ok, object payload, ProtocolError error)
    {
        var message = new ResponseMessage
        {
            Id = id,
            Ok = ok,
            Payload = ok ? ProtocolJson.ToElement(payload) : null,
            Error = ok ? null : error ?? new ProtocolError(ErrorCodes.InternalError, "Unknown error."),
        };
        _outbound.Writer.TryWrite(message);
    }

    private async Task WriterLoopAsync(CancellationToken token)
    {
        try
        {
            while (await _outbound.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_outbound.Reader.TryRead(out var message))
                {
                    var json = message switch
                    {
                        ResponseMessage response => ProtocolJson.Serialize(response),
                        EventMessage evt => ProtocolJson.Serialize(evt),
                        _ => null,
                    };
                    if (json == null)
                        continue;
                    await _framer.WriteLineAsync(json, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch (ProtocolException)
        {
            _abort.Cancel();
        }
        catch (IOException)
        {
            _abort.Cancel();
        }
        catch (ObjectDisposedException)
        {
            _abort.Cancel();
        }
    }

    private static bool TokensMatch(string provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected))
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public ValueTask DisposeAsync()
    {
        _abort.Cancel();
        _outbound.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
