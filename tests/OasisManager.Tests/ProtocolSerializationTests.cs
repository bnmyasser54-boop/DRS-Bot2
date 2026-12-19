using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using Xunit;

namespace OasisManager.Tests;

public class ProtocolSerializationTests
{
    [Fact]
    public void Request_roundtrip_preserves_correlation_id_and_payload()
    {
        var original = new RequestMessage
        {
            Id = "abc123",
            Op = Operations.GeneralUpdate,
            Payload = ProtocolJson.ToElement(new { changes = new Dictionary<string, object> { ["startBot"] = true } }),
        };

        var json = ProtocolJson.Serialize(original);
        Assert.Contains("\"type\":\"request\"", json);
        Assert.Contains("\"op\":\"general.update\"", json);
        Assert.Contains("\"id\":\"abc123\"", json);

        var parsed = ProtocolJson.Deserialize<RequestMessage>(json);
        Assert.Equal("abc123", parsed.Id);
        Assert.Equal(Operations.GeneralUpdate, parsed.Op);
        Assert.Equal(MessageTypes.Request, parsed.Type);
        Assert.True(parsed.Payload.HasValue);
        Assert.True(parsed.Payload.Value.GetProperty("changes").GetProperty("startBot").GetBoolean());
    }

    [Fact]
    public void Response_roundtrip_preserves_error_fields()
    {
        var original = new ResponseMessage
        {
            Id = "id-1",
            Ok = false,
            Error = new ProtocolError(ErrorCodes.AgentNotConnected, "Agent server is not connected."),
        };

        var json = ProtocolJson.Serialize(original);
        var parsed = ProtocolJson.Deserialize<ResponseMessage>(json);
        Assert.False(parsed.Ok);
        Assert.Null(parsed.Payload);
        Assert.Equal(ErrorCodes.AgentNotConnected, parsed.Error.Code);
        Assert.Equal("Agent server is not connected.", parsed.Error.Message);
    }

    [Fact]
    public void Handshake_roundtrip_and_hello_defaults()
    {
        var hello = new HelloMessage { Token = "secret-token-value", Client = new ClientInfo { Name = "OasisManager", Version = "1.0.0" } };
        var helloJson = ProtocolJson.Serialize(hello);
        Assert.Contains("\"type\":\"hello\"", helloJson);
        Assert.Contains("\"protocol\":1", helloJson);

        var handshake = new HandshakeMessage
        {
            Ok = true,
            ProcessId = 123,
            Profile = "Default",
            BridgeVersion = "1.0.0",
            BotVersion = "2.10.1",
            Capabilities = Operations.All,
        };
        var json = ProtocolJson.Serialize(handshake);
        Assert.Contains("\"type\":\"handshake\"", json);
        var parsed = ProtocolJson.Deserialize<HandshakeMessage>(json);
        Assert.True(parsed.Ok);
        Assert.Equal(123, parsed.ProcessId);
        Assert.Equal(Operations.All.Length, parsed.Capabilities.Length);
    }

    [Fact]
    public void Event_roundtrip_preserves_sequence_and_payload()
    {
        var evt = new EventMessage
        {
            Event = BridgeEvents.BotStarted,
            Sequence = 7,
            Payload = ProtocolJson.ToElement(new { running = true }),
        };
        var parsed = ProtocolJson.Deserialize<EventMessage>(ProtocolJson.Serialize(evt));
        Assert.Equal(BridgeEvents.BotStarted, parsed.Event);
        Assert.Equal(7, parsed.Sequence);
        Assert.True(parsed.Payload.Value.GetProperty("running").GetBoolean());
    }

    [Fact]
    public void Operation_catalog_contains_all_required_groups_and_rejects_unknown()
    {
        var expected = new[]
        {
            "system.status", "system.startBot", "system.stopBot", "system.processInfo",
            "general.read", "general.update", "skills.read", "skills.update",
            "protection.read", "protection.update", "coverage.report",
        };
        foreach (var op in expected)
            Assert.True(Operations.IsAllowed(op), $"Missing operation {op}");

        Assert.False(Operations.IsAllowed("system.exec"));
        Assert.False(Operations.IsAllowed(""));
        Assert.False(Operations.IsAllowed(null));
        Assert.Equal(expected.Length, Operations.All.Length);
        Assert.Equal(Operations.All.Length, Operations.All.Distinct().Count());
    }
}
