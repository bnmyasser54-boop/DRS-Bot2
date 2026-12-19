using System;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;

namespace OasisManager.Tests;

internal sealed class FakeBridgeHandler : IBridgeHandler
{
    public BridgeIdentity Identity { get; set; } = new()
    {
        ProcessId = 4242,
        Profile = "Default",
        BridgeVersion = "1.0.0",
        BotVersion = "2.10.1",
        UserRoot = @"C:\Users\test\AppData\Local\OasisManager\Profiles\Default\User",
        StartedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Capabilities = Operations.All,
    };

    public Func<string, JsonElement?, CancellationToken, Task<BridgeOperationResult>> OnHandle { get; set; }

    public int CallCount { get; private set; }

    public BridgeIdentity GetIdentity() => Identity;

    public Task<BridgeOperationResult> HandleAsync(string operation, JsonElement? payload, CancellationToken cancellationToken)
    {
        CallCount++;
        if (OnHandle != null)
            return OnHandle(operation, payload, cancellationToken);
        return Task.FromResult(BridgeOperationResult.Success(new { operation, ok = true }));
    }
}

internal sealed class ConnectedPipePair : IAsyncDisposable
{
    public NamedPipeServerStream Server { get; private set; }
    public NamedPipeClientStream Client { get; private set; }
    public string PipeName { get; private set; }

    public static async Task<ConnectedPipePair> CreateAsync(string prefix = "OasisManagerTest")
    {
        var name = prefix + "-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            64 * 1024,
            64 * 1024);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var waitTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await waitTask;
        return new ConnectedPipePair { Server = server, Client = client, PipeName = name };
    }

    public ValueTask DisposeAsync()
    {
        try { Client.Dispose(); } catch { }
        try { Server.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }
}
