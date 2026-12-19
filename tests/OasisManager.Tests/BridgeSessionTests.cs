using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using Xunit;

namespace OasisManager.Tests;

public class BridgeSessionTests
{
    private const string Token = "unit-test-token-5c1f0e3b9a8d4f7e";

    private static async Task<string> ReadLineAsync(NdjsonFramer framer, int timeoutMs = 5000)
    {
        var task = framer.ReadLineAsync().AsTask();
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        Assert.True(completed == task, "Timed out waiting for a protocol line.");
        return await task;
    }

    private static async Task<HandshakeMessage> SendHelloAsync(
        NdjsonFramer clientFramer,
        string token = Token,
        int protocol = ProtocolConstants.Version)
    {
        var hello = new HelloMessage
        {
            Protocol = protocol,
            Token = token,
            Client = new ClientInfo { Name = "OasisManager.Tests", Version = "1.0.0" },
        };
        await clientFramer.WriteLineAsync(ProtocolJson.Serialize(hello));
        var line = await ReadLineAsync(clientFramer);
        Assert.NotNull(line);
        var message = ProtocolJson.Deserialize<HandshakeMessage>(line);
        Assert.Equal(MessageTypes.Handshake, message.Type);
        return message;
    }

    private static async Task<ResponseMessage> SendRequestAndReadResponseAsync(
        NdjsonFramer clientFramer,
        RequestMessage request)
    {
        await clientFramer.WriteLineAsync(ProtocolJson.Serialize(request));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var line = await ReadLineAsync(clientFramer, 3000);
            Assert.NotNull(line);
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var type = doc.RootElement.GetProperty("type").GetString();
            if (type == MessageTypes.Event)
                continue;
            var response = ProtocolJson.Deserialize<ResponseMessage>(line);
            Assert.Equal(MessageTypes.Response, response.Type);
            if (response.Id == request.Id)
                return response;
        }
        throw new TimeoutException("Response was not received.");
    }

    [Fact]
    public async Task Valid_handshake_returns_identity_and_processes_requests()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = (op, payload, ct) => Task.FromResult(BridgeOperationResult.Success(new { echoedOp = op })),
        };
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, handler);
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);

        var handshake = await SendHelloAsync(client);
        Assert.True(handshake.Ok);
        Assert.Null(handshake.Error);
        Assert.Equal(ProtocolConstants.Version, handshake.Protocol);
        Assert.Equal(4242, handshake.ProcessId);
        Assert.Equal("Default", handshake.Profile);
        Assert.Equal("2.10.1", handshake.BotVersion);
        Assert.Equal(Operations.All.Length, handshake.Capabilities.Length);
        Assert.True(session.IsAuthenticated);

        var response = await SendRequestAndReadResponseAsync(client, new RequestMessage
        {
            Id = "corr-1",
            Op = Operations.SystemStatus,
            Payload = ProtocolJson.ToElement(new { verbose = true }),
        });
        Assert.True(response.Ok);
        Assert.Equal("corr-1", response.Id);
        Assert.Equal(Operations.SystemStatus, response.Payload.Value.GetProperty("echoedOp").GetString());
        Assert.Equal(1, handler.CallCount);

        await session.DisposeAsync();
        await pair.Client.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Wrong_token_is_rejected_with_unauthorized_and_no_requests_run()
    {
        var handler = new FakeBridgeHandler();
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, handler);
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);

        var handshake = await SendHelloAsync(client, token: "wrong-token");
        Assert.False(handshake.Ok);
        Assert.Equal(ErrorCodes.Unauthorized, handshake.Error.Code);
        Assert.False(session.IsAuthenticated);
        Assert.Equal(0, handler.CallCount);
        Assert.False(session.PublishEvent(BridgeEvents.StatusChanged, new { }));

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.IsAuthenticated);
    }

    [Fact]
    public async Task Empty_or_missing_token_is_rejected()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);

        var handshake = await SendHelloAsync(client, token: "");
        Assert.False(handshake.Ok);
        Assert.Equal(ErrorCodes.Unauthorized, handshake.Error.Code);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Protocol_version_mismatch_is_rejected()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);

        var handshake = await SendHelloAsync(client, protocol: ProtocolConstants.Version + 1);
        Assert.False(handshake.Ok);
        Assert.Equal(ErrorCodes.ProtocolMismatch, handshake.Error.Code);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task First_message_that_is_not_hello_is_rejected()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);

        await client.WriteLineAsync("{\"type\":\"request\",\"id\":\"x\",\"op\":\"system.status\"}");
        var line = await ReadLineAsync(client);
        var handshake = ProtocolJson.Deserialize<HandshakeMessage>(line);
        Assert.False(handshake.Ok);
        Assert.Equal(ErrorCodes.InvalidRequest, handshake.Error.Code);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Malformed JSON as first message is also rejected cleanly.
        await using var pair2 = await ConnectedPipePair.CreateAsync();
        var session2 = new BridgeServerSession(pair2.Server, Token, new FakeBridgeHandler());
        var run2 = session2.RunAsync();
        var client2 = new NdjsonFramer(pair2.Client);
        await client2.WriteLineAsync("not json");
        var line2 = await ReadLineAsync(client2);
        var handshake2 = ProtocolJson.Deserialize<HandshakeMessage>(line2);
        Assert.False(handshake2.Ok);
        Assert.Equal(ErrorCodes.InvalidRequest, handshake2.Error.Code);
        await run2.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Unknown_operation_returns_unsupported_operation_with_correlation_id()
    {
        var handler = new FakeBridgeHandler();
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, handler);
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        Assert.True((await SendHelloAsync(client)).Ok);

        var response = await SendRequestAndReadResponseAsync(client, new RequestMessage
        {
            Id = "unknown-1",
            Op = "system.executeArbitraryCommand",
        });
        Assert.False(response.Ok);
        Assert.Equal("unknown-1", response.Id);
        Assert.Equal(ErrorCodes.UnsupportedOperation, response.Error.Code);
        Assert.Equal(0, handler.CallCount);

        await session.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Missing_correlation_id_and_malformed_json_return_invalid_request()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        Assert.True((await SendHelloAsync(client)).Ok);

        await client.WriteLineAsync("{\"type\":\"request\",\"op\":\"system.status\"}");
        var line = await ReadLineAsync(client);
        var response = ProtocolJson.Deserialize<ResponseMessage>(line);
        Assert.False(response.Ok);
        Assert.Equal(ErrorCodes.InvalidRequest, response.Error.Code);

        await client.WriteLineAsync("{not valid json");
        var line2 = await ReadLineAsync(client);
        var response2 = ProtocolJson.Deserialize<ResponseMessage>(line2);
        Assert.False(response2.Ok);
        Assert.Equal(ErrorCodes.InvalidRequest, response2.Error.Code);

        await session.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Handler_exception_returns_internal_error_without_leaking_exception_message()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = (op, payload, ct) => throw new InvalidOperationException("top-secret-detail"),
        };
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, handler);
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        Assert.True((await SendHelloAsync(client)).Ok);

        var response = await SendRequestAndReadResponseAsync(client, new RequestMessage
        {
            Id = "boom",
            Op = Operations.GeneralRead,
        });
        Assert.False(response.Ok);
        Assert.Equal("boom", response.Id);
        Assert.Equal(ErrorCodes.InternalError, response.Error.Code);
        Assert.DoesNotContain("top-secret-detail", response.Error.Message);

        await session.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Handler_failure_result_is_passed_through_as_structured_error()
    {
        var handler = new FakeBridgeHandler
        {
            OnHandle = (op, payload, ct) => Task.FromResult(
                BridgeOperationResult.Failure(ErrorCodes.AgentNotConnected, "Agent server is not connected.")),
        };
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, handler);
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        Assert.True((await SendHelloAsync(client)).Ok);

        var response = await SendRequestAndReadResponseAsync(client, new RequestMessage
        {
            Id = "start-1",
            Op = Operations.SystemStartBot,
        });
        Assert.False(response.Ok);
        Assert.Equal(ErrorCodes.AgentNotConnected, response.Error.Code);

        await session.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Server_events_are_delivered_with_monotonic_sequence()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        var handshake = await SendHelloAsync(client);
        Assert.True(handshake.Ok);

        Assert.True(session.PublishEvent(BridgeEvents.StatusChanged, new { running = false }));
        Assert.True(session.PublishEvent(BridgeEvents.BotStarted, new { running = true }));

        var first = ProtocolJson.Deserialize<EventMessage>(await ReadLineAsync(client));
        var second = ProtocolJson.Deserialize<EventMessage>(await ReadLineAsync(client));
        Assert.Equal(MessageTypes.Event, first.Type);
        Assert.Equal(BridgeEvents.StatusChanged, first.Event);
        Assert.Equal(BridgeEvents.BotStarted, second.Event);
        Assert.True(second.Sequence > first.Sequence);
        Assert.True(second.Payload.Value.GetProperty("running").GetBoolean());

        await session.DisposeAsync();
        await Task.WhenAny(runTask, Task.Delay(3000));
    }

    [Fact]
    public async Task Oversized_request_frame_is_rejected_with_message_too_large()
    {
        await using var pair = await ConnectedPipePair.CreateAsync();
        var session = new BridgeServerSession(pair.Server, Token, new FakeBridgeHandler());
        var runTask = session.RunAsync();
        var client = new NdjsonFramer(pair.Client);
        Assert.True((await SendHelloAsync(client)).Ok);

        var huge = "{\"type\":\"request\",\"id\":\"huge\",\"op\":\"system.status\",\"payload\":\"" +
                   new string('a', ProtocolConstants.MaxMessageBytes + 10) + "\"}\n";
        // Bypass the client framer's own limit to simulate a misbehaving/hostile client.
        var raw = System.Text.Encoding.UTF8.GetBytes(huge);
        await pair.Client.WriteAsync(raw.AsMemory(0, raw.Length));
        await pair.Client.FlushAsync();

        var line = await ReadLineAsync(client, 10000);
        Assert.NotNull(line);
        var response = ProtocolJson.Deserialize<ResponseMessage>(line);
        Assert.False(response.Ok);
        Assert.Equal(ErrorCodes.MessageTooLarge, response.Error.Code);
        await runTask.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
