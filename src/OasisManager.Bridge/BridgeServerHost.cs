using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;

namespace OasisManager.Bridge;

/// <summary>
/// Owns the single authenticated Named Pipe of this OasisBot process. The pipe is restricted to
/// the current Windows user (<see cref="PipeOptions.CurrentUserOnly"/>) and accepts one client
/// at a time; a new pipe instance is created for the next client after a disconnect.
/// </summary>
internal sealed class BridgeServerHost
{
    private const int BufferSize = 64 * 1024;

    private readonly string _pipeName;
    private readonly string _token;
    private readonly IBridgeHandler _handler;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private NamedPipeServerStream _pipe;
    private BridgeServerSession _session;
    private Task _acceptTask;
    private int _started;
    private int _disposed;

    public BridgeServerHost(string pipeName, string token, IBridgeHandler handler, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        if (string.IsNullOrEmpty(token))
            throw new ArgumentException("Token is required.", nameof(token));

        _pipeName = pipeName;
        _token = token;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _log = log;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

        // Create the first instance synchronously so an invalid pipe name fails fast.
        var first = CreatePipe();
        lock (_gate)
            _pipe = first;

        _acceptTask = Task.Run(() => AcceptLoopAsync(first));
    }

    public bool PublishEvent(string eventName, object payload = null)
    {
        var session = Volatile.Read(ref _session);
        return session != null && session.IsAuthenticated && session.PublishEvent(eventName, payload);
    }

    private NamedPipeServerStream CreatePipe()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            BufferSize,
            BufferSize);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream initialPipe)
    {
        var token = _cts.Token;
        var pipe = initialPipe;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    _log?.Invoke("bridge client connected; awaiting authentication");

                    var session = new BridgeServerSession(pipe, _token, _handler, _log);
                    if (Volatile.Read(ref _disposed) == 1)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        break;
                    }

                    Volatile.Write(ref _session, session);
                    await session.RunAsync(token).ConfigureAwait(false);
                    Volatile.Write(ref _session, null);
                    await session.DisposeAsync().ConfigureAwait(false);
                    _log?.Invoke("bridge session ended; waiting for the next connection");
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        break;
                    _log?.Invoke("bridge connection error: " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_pipe, pipe))
                            _pipe = null;
                    }

                    try
                    {
                        pipe?.Dispose();
                    }
                    catch
                    {
                        // ignore
                    }

                    pipe = null;
                }

                if (token.IsCancellationRequested)
                    break;

                try
                {
                    pipe = CreatePipe();
                    lock (_gate)
                        _pipe = pipe;
                }
                catch (Exception ex)
                {
                    _log?.Invoke("bridge could not recreate pipe: " + ex.GetType().Name + ": " + ex.Message);
                    break;
                }

                // Small pause so a crashing client cannot cause a tight reconnect loop.
                try
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pipe, pipe))
                    _pipe = null;
            }

            try
            {
                pipe?.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignore
        }

        BridgeServerSession session;
        lock (_gate)
        {
            session = _session;
            try
            {
                _pipe?.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        if (session != null)
        {
            try
            {
                session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // ignore
            }
        }
    }
}
