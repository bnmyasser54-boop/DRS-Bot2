using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OasisManager.Shared.Protocol;

/// <summary>Raised when the Bridge returns an error or the connection fails during a request.</summary>
public sealed class BridgeRequestException : Exception
{
    public string Code { get; }

    public BridgeRequestException(string code, string message)
        : base(message)
    {
        Code = code ?? string.Empty;
    }
}

/// <summary>
/// Named-pipe client used by the Manager. Maintains request/response correlation ids,
/// handles server events, and fails pending requests on disconnect.
/// </summary>
public sealed class PipeBridgeClient : IAsyncDisposable
{
    private sealed class TypeOnly
    {
        public string Type { get; set; }
    }

    private readonly NamedPipeClientStream _pipe;
    private readonly NdjsonFramer _framer;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ResponseMessage>> _pending = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<HandshakeMessage> _handshakeTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _readTask;
    private int _disconnectedRaised;

    private PipeBridgeClient(string pipeName, NamedPipeClientStream pipe)
    {
        _pipeName = pipeName;
        _pipe = pipe;
        _framer = new NdjsonFramer(pipe);
    }

    public HandshakeMessage Handshake { get; private set; }

    public bool IsConnected { get; private set; }

    public string PipeName => _pipeName;

    /// <summary>Raised on the read-loop thread for every server event.</summary>
    public event Action<EventMessage> EventReceived;

    /// <summary>Raised once when the connection ends. Argument is a short reason.</summary>
    public event Action<string> Disconnected;

    public static async Task<PipeBridgeClient> ConnectAsync(
        string pipeName,
        string token,
        string clientName,
        string clientVersion,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        if (string.IsNullOrEmpty(token))
            throw new ArgumentException("Token is required.", nameof(token));

        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Identification);

        var client = new PipeBridgeClient(pipeName, pipe);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(timeout);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            var hello = new HelloMessage
            {
                Protocol = ProtocolConstants.Version,
                Token = token,
                Client = new ClientInfo { Name = clientName, Version = clientVersion },
            };
            await client._framer.WriteLineAsync(ProtocolJson.Serialize(hello), connectCts.Token).ConfigureAwait(false);
            client._readTask = Task.Run(() => client.ReadLoopAsync(client._cts.Token), CancellationToken.None);

            HandshakeMessage handshake;
            try
            {
                handshake = await client._handshakeTcs.Task
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new BridgeRequestException(ErrorCodes.Timeout, "Bridge handshake timed out.");
            }

            if (handshake == null)
                throw new BridgeRequestException(ErrorCodes.Disconnected, "Bridge closed the connection during handshake.");
            if (!handshake.Ok)
                throw new BridgeRequestException(
                    handshake.Error?.Code ?? ErrorCodes.Unauthorized,
                    handshake.Error?.Message ?? "Bridge handshake rejected.");
            if (handshake.Protocol != ProtocolConstants.Version)
                throw new BridgeRequestException(
                    ErrorCodes.ProtocolMismatch,
                    $"Bridge protocol {handshake.Protocol} does not match expected {ProtocolConstants.Version}.");

            client.Handshake = handshake;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<JsonElement?> RequestAsync(
        string operation,
        object payload = null,
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            throw new BridgeRequestException(ErrorCodes.NotConnected, "Not connected to the Bridge.");

        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, tcs))
            throw new InvalidOperationException("Correlation id collision.");

        try
        {
            var request = new RequestMessage
            {
                Id = id,
                Op = operation,
                Payload = ProtocolJson.ToElement(payload),
            };
            try
            {
                await _framer.WriteLineAsync(ProtocolJson.Serialize(request), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                throw new BridgeRequestException(ErrorCodes.Disconnected, "Connection to the Bridge was lost.");
            }

            ResponseMessage response;
            try
            {
                response = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new BridgeRequestException(ErrorCodes.Timeout, $"Request '{operation}' timed out.");
            }

            if (!response.Ok)
                throw new BridgeRequestException(
                    response.Error?.Code ?? ErrorCodes.InternalError,
                    response.Error?.Message ?? "Bridge operation failed.");

            return response.Payload;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<T> RequestAsync<T>(
        string operation,
        object payload = null,
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        var element = await RequestAsync(operation, payload, timeoutMs, cancellationToken).ConfigureAwait(false);
        if (element is null)
            return default;
        return element.Value.Deserialize<T>(ProtocolJson.Options);
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        var reason = ErrorCodes.Disconnected;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await _framer.ReadLineAsync(token).ConfigureAwait(false);
                if (line == null)
                    break;

                TypeOnly header;
                try
                {
                    header = ProtocolJson.Deserialize<TypeOnly>(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                switch (header?.Type)
                {
                    case MessageTypes.Handshake:
                    {
                        var handshake = ProtocolJson.Deserialize<HandshakeMessage>(line);
                        if (handshake != null && handshake.Ok)
                        {
                            Handshake = handshake;
                            IsConnected = true;
                        }
                        _handshakeTcs.TrySetResult(handshake);
                        break;
                    }
                    case MessageTypes.Response:
                    {
                        var response = ProtocolJson.Deserialize<ResponseMessage>(line);
                        if (response?.Id != null && _pending.TryRemove(response.Id, out var tcs))
                            tcs.TrySetResult(response);
                        break;
                    }
                    case MessageTypes.Event:
                    {
                        var evt = ProtocolJson.Deserialize<EventMessage>(line);
                        if (evt != null)
                        {
                            try
                            {
                                EventReceived?.Invoke(evt);
                            }
                            catch
                            {
                                // Never let a UI callback break the read loop.
                            }
                        }
                        break;
                    }
                }
            }
            reason = token.IsCancellationRequested ? "disposed" : "bridge closed the connection";
        }
        catch (OperationCanceledException)
        {
            reason = "disposed";
        }
        catch (ProtocolException ex)
        {
            reason = ex.Code;
        }
        catch (IOException)
        {
            reason = "connection closed";
        }
        catch (ObjectDisposedException)
        {
            reason = "disposed";
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name;
        }
        finally
        {
            IsConnected = false;
            var failure = new BridgeRequestException(ErrorCodes.Disconnected, "Bridge connection closed.");
            _handshakeTcs.TrySetException(failure);
            foreach (var pair in _pending)
            {
                if (_pending.TryRemove(pair.Key, out var tcs))
                    tcs.TrySetException(failure);
            }

            if (Interlocked.Exchange(ref _disconnectedRaised, 1) == 0)
            {
                try
                {
                    Disconnected?.Invoke(reason);
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // DisposeAsync can be called concurrently (shutdown path + session loop); only the first
        // caller tears the connection down, the others just wait for the read loop to finish.
        var first = Interlocked.Exchange(ref _disposed, 1) == 0;
        if (first)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
            try
            {
                _pipe.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        var readTask = _readTask;
        if (readTask != null)
        {
            try
            {
                await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        if (first)
        {
            try { _cts.Dispose(); } catch (ObjectDisposedException) { /* ignore */ }
        }
    }
}
