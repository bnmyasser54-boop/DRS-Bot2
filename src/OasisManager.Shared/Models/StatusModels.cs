using System;

namespace OasisManager.Shared.Models;

/// <summary>Snapshot of the OasisBot process/connection/bot state returned by system.status.</summary>
public sealed class StatusSnapshot
{
    public bool ProcessRunning { get; set; }
    public int ProcessId { get; set; }
    public string Profile { get; set; } = string.Empty;
    public string BotBase { get; set; } = string.Empty;
    public bool BotRunning { get; set; }
    public bool CharacterLoaded { get; set; }
    public bool GameReady { get; set; }
    public bool AgentConnected { get; set; }
    public bool Clientless { get; set; }
    public string CharacterName { get; set; } = string.Empty;
    public bool BridgeEnabled { get; set; }
    public string BridgeVersion { get; set; } = string.Empty;
    public string BotVersion { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; set; }
}

/// <summary>Process information returned by system.processInfo.</summary>
public sealed class ProcessInfoSnapshot
{
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string Profile { get; set; } = string.Empty;
    public string UserRoot { get; set; } = string.Empty;
    public string BaseDirectory { get; set; } = string.Empty;
    public string BotVersion { get; set; } = string.Empty;
    public string BridgeVersion { get; set; } = string.Empty;
    public string ProtocolVersion { get; set; } = string.Empty;
    public DateTimeOffset ProcessStartedAtUtc { get; set; }
    public DateTimeOffset BridgeStartedAtUtc { get; set; }
    public long WorkingSetBytes { get; set; }
    public bool Is64BitProcess { get; set; }
    public bool BridgeEnabled { get; set; }
}

/// <summary>Result of a settings read (general/skills/protection).</summary>
public sealed class SettingsReadResult
{
    public bool CharacterLoaded { get; set; }
    public bool ConfigLoaded { get; set; }
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement> Values { get; set; } = new();
}

/// <summary>Payload for *.update operations.</summary>
public sealed class SettingsUpdateRequest
{
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement> Changes { get; set; }
}

/// <summary>Result of a *.update operation.</summary>
public sealed class SettingsUpdateResult
{
    public SettingsReadResult Settings { get; set; }
    public string[] Updated { get; set; } = Array.Empty<string>();
}
