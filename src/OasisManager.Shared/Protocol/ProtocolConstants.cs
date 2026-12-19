using System.Collections.Generic;

namespace OasisManager.Shared.Protocol;

/// <summary>
/// Constants shared by the WPF Manager and the OasisBot Bridge plugin.
/// </summary>
public static class ProtocolConstants
{
    public const int Version = 1;

    /// <summary>Maximum size of a single NDJSON frame (bytes, excluding the newline).</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    public const string PipeNameEnvVar = "OASISBOT_BRIDGE_PIPE";
    public const string PipeTokenEnvVar = "OASISBOT_BRIDGE_TOKEN";
    public const string UserRootEnvVar = "OASISBOT_USER_ROOT";

    /// <summary>Optional non-secret Manager profile display name passed to the bot process.</summary>
    public const string ProfileNameEnvVar = "OASISMANAGER_PROFILE";

    /// <summary>Optional directory where the Bridge writes its operational log (never tokens).</summary>
    public const string LogDirEnvVar = "OASISMANAGER_LOG_DIR";

    public const string TargetBotVersion = "2.10.1";
    public const string BridgeAssemblyName = "OasisManager.Bridge";
    public const string SharedAssemblyName = "OasisManager.Shared";
    public const string ProtocolVersionLabel = "1";
}

/// <summary>Operation names accepted by the Bridge.</summary>
public static class Operations
{
    public const string SystemStatus = "system.status";
    public const string SystemStartBot = "system.startBot";
    public const string SystemStopBot = "system.stopBot";
    public const string SystemProcessInfo = "system.processInfo";

    public const string GeneralRead = "general.read";
    public const string GeneralUpdate = "general.update";

    public const string SkillsRead = "skills.read";
    public const string SkillsUpdate = "skills.update";

    public const string ProtectionRead = "protection.read";
    public const string ProtectionUpdate = "protection.update";

    public const string CoverageReport = "coverage.report";

    public static readonly string[] All =
    {
        SystemStatus,
        SystemStartBot,
        SystemStopBot,
        SystemProcessInfo,
        GeneralRead,
        GeneralUpdate,
        SkillsRead,
        SkillsUpdate,
        ProtectionRead,
        ProtectionUpdate,
        CoverageReport,
    };

    private static readonly HashSet<string> Allowed = new(All, System.StringComparer.Ordinal);

    public static bool IsAllowed(string operation) =>
        !string.IsNullOrEmpty(operation) && Allowed.Contains(operation);
}

/// <summary>Event names pushed by the Bridge to connected clients.</summary>
public static class BridgeEvents
{
    public const string CharacterLoaded = "character.loaded";
    public const string BotStarted = "bot.started";
    public const string BotStopped = "bot.stopped";
    public const string ConnectionDisconnected = "connection.disconnected";
    public const string StatusChanged = "status.changed";
}

/// <summary>Structured error codes returned in error responses / handshake failures.</summary>
public static class ErrorCodes
{
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
    public const string UnsupportedOperation = "UNSUPPORTED_OPERATION";
    public const string InvalidPayload = "INVALID_PAYLOAD";
    public const string MessageTooLarge = "MESSAGE_TOO_LARGE";
    public const string CharacterNotLoaded = "CHARACTER_NOT_LOADED";
    public const string AgentNotConnected = "AGENT_NOT_CONNECTED";
    public const string NoBotbase = "NO_BOTBASE";
    public const string BotAlreadyRunning = "BOT_ALREADY_RUNNING";
    public const string BotNotRunning = "BOT_NOT_RUNNING";
    public const string InternalError = "INTERNAL_ERROR";
    public const string Timeout = "TIMEOUT";
    public const string Disconnected = "DISCONNECTED";
    public const string NotConnected = "NOT_CONNECTED";
    public const string UpdateFailed = "UPDATE_FAILED";
    public const string HashMismatch = "HASH_MISMATCH";
    public const string InvalidPackage = "INVALID_PACKAGE";
}
