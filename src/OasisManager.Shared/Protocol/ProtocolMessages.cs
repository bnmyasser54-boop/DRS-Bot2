using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OasisManager.Shared.Protocol;

/// <summary>Message types on the newline-delimited JSON protocol.</summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string Handshake = "handshake";
    public const string Request = "request";
    public const string Response = "response";
    public const string Event = "event";
}

public sealed class ClientInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; }
}

/// <summary>First message sent by the Manager after connecting to the pipe.</summary>
public sealed class HelloMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = MessageTypes.Hello;

    [JsonPropertyName("protocol")]
    public int Protocol { get; set; } = ProtocolConstants.Version;

    [JsonPropertyName("token")]
    public string Token { get; set; }

    [JsonPropertyName("client")]
    public ClientInfo Client { get; set; } = new ClientInfo();
}

/// <summary>Response to <see cref="HelloMessage"/>; never contains the token.</summary>
public sealed class HandshakeMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = MessageTypes.Handshake;

    [JsonPropertyName("protocol")]
    public int Protocol { get; set; } = ProtocolConstants.Version;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public ProtocolError Error { get; set; }

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("profile")]
    public string Profile { get; set; }

    [JsonPropertyName("bridgeVersion")]
    public string BridgeVersion { get; set; }

    [JsonPropertyName("botVersion")]
    public string BotVersion { get; set; }

    [JsonPropertyName("userRoot")]
    public string UserRoot { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }

    [JsonPropertyName("capabilities")]
    public string[] Capabilities { get; set; } = Array.Empty<string>();
}

public sealed class RequestMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = MessageTypes.Request;

    /// <summary>Correlation identifier. Echoed on the matching response.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("op")]
    public string Op { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }
}

public sealed class ResponseMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = MessageTypes.Response;

    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }

    [JsonPropertyName("error")]
    public ProtocolError Error { get; set; }
}

public sealed class EventMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = MessageTypes.Event;

    [JsonPropertyName("event")]
    public string Event { get; set; }

    [JsonPropertyName("sequence")]
    public long Sequence { get; set; }

    [JsonPropertyName("timestampUtc")]
    public DateTimeOffset TimestampUtc { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }
}

public sealed class ProtocolError
{
    [JsonPropertyName("code")]
    public string Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; }

    public ProtocolError() { }

    public ProtocolError(string code, string message)
    {
        Code = code;
        Message = message;
    }
}

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static JsonElement? ToElement(object value)
    {
        if (value is null)
            return null;
        if (value is JsonElement element)
            return element;
        return JsonSerializer.SerializeToElement(value, value.GetType(), Options);
    }

    public static T ToObject<T>(JsonElement? element)
    {
        if (element is null)
            return default;
        return element.Value.Deserialize<T>(Options);
    }
}
