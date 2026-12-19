using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using Xunit;

namespace OasisManager.Tests;

public class PipeBridgeClientTests
{
    private const string Token = "client-test-token-91f4a7c2d8e54b10";

    private sealed class TestPipeServer : IAsyncDisposable
    {
        public string PipeName { get; private set; }
        public NamedPipeServerStream Pipe { get; private set; }
        public CancellationTokenSource Cts { get; private set; }
        public Task Task { get; private set; }
        public Task<BridgeServerSession> Session { get; private set; }

        public static TestPipeServer Start(FakeBridgeHandler handler, string expectedToken = Token)
        {
            var name = "OasisManagerClientTest-" + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(
                name,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                64 * 1024,
                64 * 1024);
            var cts = new CancellationTokenSource();
            var sessionTcs = new TaskCompletionSource<BridgeServerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new TestPipeServer { PipeName = name, Pipe = pipe, Cts = cts, Session = sessionTcs.Task };
            server.Task = Task.Run(async () =>
            {
                try
                {
                    await pipe.WaitForConnectionAsync(cts.Token);
                    var session = new BridgeServerSession(pipe, expectedToken, handler);
                    sessionTcs.TrySetResult(session);
                    await session.RunAsync(cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (System.IO.IOException) { }
            });
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            try { Pipe.Dispose(); } catch { }
            try { await Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            Cts.Dispose();
        }
    }

    [Fact]
    public async Task Client_connects_authenticates_and_correlates_out_of_order_responses()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = async (op, payload, ct) =>
            {
                var delay = payload?.GetProperty("delayMs").GetInt32() ?? 0;
                var tag = payload?.GetProperty("tag").GetString();
                await Task.Delay(delay, ct);
                return BridgeOperationResult.Success(new { op, tag });
            },
        };
        await using var server = TestPipeServer.Start(handler);
        await using var client = await PipeBridgeClient.ConnectAsync(
            server.PipeName, Token, "OasisManager.Tests", "1.0.0", TimeSpan.FromSeconds(5));

        Assert.True(client.IsConnected);
        Assert.Equal(4242, client.Handshake.ProcessId);
        Assert.Equal("Default", client.Handshake.Profile);

        var slow = client.RequestAsync<JsonElement>(Operations.SystemStatus, new { delayMs = 150, tag = "slow" });
        var fast = client.RequestAsync<JsonElement>(Operations.SystemStatus, new { delayMs = 5, tag = "fast" });
        var results = await Task.WhenAll(slow, fast).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("slow", results[0].GetProperty("tag").GetString());
        Assert.Equal("fast", results[1].GetProperty("tag").GetString());
        Assert.Equal(Operations.SystemStatus, results[0].GetProperty("op").GetString());
    }

    [Fact]
    public async Task Client_receives_server_events()
    {
        var handler = new FakeBridgeHandler();
        await using var server = TestPipeServer.Start(handler);
        await using var client = await PipeBridgeClient.ConnectAsync(
            server.PipeName, Token, "OasisManager.Tests", "1.0.0", TimeSpan.FromSeconds(5));

        var received = new TaskCompletionSource<EventMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EventReceived += evt => received.TrySetResult(evt);

        var session = await server.Session.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.PublishEvent(BridgeEvents.CharacterLoaded, new { character = "Tester" }));

        var evt = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BridgeEvents.CharacterLoaded, evt.Event);
        Assert.Equal("Tester", evt.Payload.Value.GetProperty("character").GetString());
        Assert.True(evt.Sequence > 0);
    }

    [Fact]
    public async Task Client_wrong_token_fails_with_unauthorized()
    {
        var handler = new FakeBridgeHandler();
        await using var server = TestPipeServer.Start(handler);
        var ex = await Assert.ThrowsAsync<BridgeRequestException>(() =>
            PipeBridgeClient.ConnectAsync(server.PipeName, "wrong-token", "OasisManager.Tests", "1.0.0", TimeSpan.FromSeconds(5)));
        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Client_bridge_error_response_becomes_typed_exception()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = (op, payload, ct) => Task.FromResult(
                BridgeOperationResult.Failure(ErrorCodes.AgentNotConnected, "Agent server is not connected.")),
        };
        await using var server = TestPipeServer.Start(handler);
        await using var client = await PipeBridgeClient.ConnectAsync(
            server.PipeName, Token, "OasisManager.Tests", "1.0.0", TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<BridgeRequestException>(() =>
            client.RequestAsync(Operations.SystemStartBot));
        Assert.Equal(ErrorCodes.AgentNotConnected, ex.Code);
    }

    [Fact]
    public async Task Client_fails_pending_request_and_raises_disconnected_when_server_closes()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = async (op, payload, ct) =>
            {
                await Task.Delay(5000, ct);
                return BridgeOperationResult.Success(new { });
            },
        };
        var server = TestPipeServer.Start(handler);
        await using var client = await PipeBridgeClient.ConnectAsync(
            server.PipeName, Token, "OasisManager.Tests", "1.0.0", TimeSpan.FromSeconds(5));

        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += reason => disconnected.TrySetResult(reason);

        var pending = client.RequestAsync(Operations.SystemStatus, timeoutMs: 10000);
        await Task.Delay(150);
        await server.DisposeAsync();

        var ex = await Assert.ThrowsAsync<BridgeRequestException>(() => pending);
        Assert.Equal(ErrorCodes.Disconnected, ex.Code);
        Assert.False(client.IsConnected);

        var reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }
}
