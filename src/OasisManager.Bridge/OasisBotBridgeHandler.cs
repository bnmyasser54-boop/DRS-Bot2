using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Coverage;
using OasisManager.Shared.Models;
using OasisManager.Shared.Protocol;
using OasisManager.Shared.Settings;
using RSBot.Core;
using RSBot.Core.Components;

namespace OasisManager.Bridge;

/// <summary>
/// Implements the Bridge operations against the verified OasisBot 2.10.1 APIs:
/// Kernel.Bot, Game, Kernel.Proxy, GlobalConfig, PlayerConfig and ProfileManager.
/// Only whitelisted settings from <see cref="SettingsCatalog"/> can be read or written.
/// </summary>
internal sealed class OasisBotBridgeHandler : IBridgeHandler
{
    private readonly BridgeRuntime _runtime;
    private readonly Action<string> _log;
    private readonly Lazy<BridgeIdentity> _identity;

    public OasisBotBridgeHandler(BridgeRuntime runtime, Action<string> log)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _log = log;
        _identity = new Lazy<BridgeIdentity>(CreateIdentity, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public BridgeIdentity GetIdentity() => _identity.Value;

    public Task<BridgeOperationResult> HandleAsync(
        string operation,
        JsonElement? payload,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        BridgeOperationResult result;
        try
        {
            switch (operation)
            {
                case Operations.SystemStatus:
                    result = BridgeOperationResult.Success(BuildStatus());
                    break;
                case Operations.SystemProcessInfo:
                    result = BridgeOperationResult.Success(BuildProcessInfo());
                    break;
                case Operations.SystemStartBot:
                    result = StartBot();
                    break;
                case Operations.SystemStopBot:
                    result = StopBot();
                    break;
                case Operations.GeneralRead:
                    result = BridgeOperationResult.Success(ReadSettings(SettingsGroup.General));
                    break;
                case Operations.GeneralUpdate:
                    result = UpdateSettings(SettingsGroup.General, payload);
                    break;
                case Operations.SkillsRead:
                    result = BridgeOperationResult.Success(ReadSettings(SettingsGroup.Skills));
                    break;
                case Operations.SkillsUpdate:
                    result = UpdateSettings(SettingsGroup.Skills, payload);
                    break;
                case Operations.ProtectionRead:
                    result = BridgeOperationResult.Success(ReadSettings(SettingsGroup.Protection));
                    break;
                case Operations.ProtectionUpdate:
                    result = UpdateSettings(SettingsGroup.Protection, payload);
                    break;
                case Operations.CoverageReport:
                    result = BridgeOperationResult.Success(CoverageMatrix.Build());
                    break;
                default:
                    result = BridgeOperationResult.Failure(ErrorCodes.UnsupportedOperation, "Unsupported operation.");
                    break;
            }
        }
        catch (JsonException)
        {
            result = BridgeOperationResult.Failure(ErrorCodes.InvalidPayload, "Payload is not valid for this operation.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"operation {operation} failed: {ex.GetType().Name}: {ex.Message}");
            result = BridgeOperationResult.Failure(ErrorCodes.InternalError, "Operation failed inside the bot.");
        }

        return Task.FromResult(result);
    }

    // ------------------------------------------------------------------ system.*

    private BridgeOperationResult StartBot()
    {
        if (Kernel.Bot == null)
            return BridgeOperationResult.Failure(ErrorCodes.InternalError, "The OasisBot core is not initialized.");

        if (Kernel.Proxy == null || !Kernel.Proxy.IsConnectedToAgentserver)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.AgentNotConnected,
                "Agent server is not connected. Log in through the Original Bot window first.");
        }

        if (Game.Player == null)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.CharacterNotLoaded,
                "Character is not loaded. Log in through the Original Bot window first.");
        }

        if (Kernel.Bot.Botbase == null)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.NoBotbase,
                "No botbase is selected. Select one in the Original Bot window.");
        }

        if (Kernel.Bot.Running)
            return BridgeOperationResult.Failure(ErrorCodes.BotAlreadyRunning, "The bot is already running.");

        _runtime.InvokeOnUi(() =>
        {
            if (Kernel.Bot != null && !Kernel.Bot.Running)
                Kernel.Bot.Start();
        });

        _log?.Invoke("system.startBot: bot started");
        return BridgeOperationResult.Success(BuildStatus());
    }

    private BridgeOperationResult StopBot()
    {
        if (Kernel.Bot == null)
            return BridgeOperationResult.Failure(ErrorCodes.InternalError, "The OasisBot core is not initialized.");

        if (!Kernel.Bot.Running)
            return BridgeOperationResult.Failure(ErrorCodes.BotNotRunning, "The bot is not running.");

        _runtime.InvokeOnUi(() => Kernel.Bot?.Stop());
        _log?.Invoke("system.stopBot: bot stopped");
        return BridgeOperationResult.Success(BuildStatus());
    }

    internal StatusSnapshot BuildStatus()
    {
        var identity = GetIdentity();
        var bot = Kernel.Bot;
        var proxy = Kernel.Proxy;
        var player = Game.Player;

        return new StatusSnapshot
        {
            ProcessRunning = true,
            ProcessId = Environment.ProcessId,
            Profile = identity.Profile ?? string.Empty,
            BotBase = bot?.Botbase?.Name ?? string.Empty,
            BotRunning = bot != null && bot.Running,
            CharacterLoaded = player != null,
            GameReady = Game.Ready,
            AgentConnected = proxy != null && proxy.IsConnectedToAgentserver,
            Clientless = Game.Clientless,
            CharacterName = player?.Name ?? string.Empty,
            BridgeEnabled = true,
            BridgeVersion = identity.BridgeVersion ?? string.Empty,
            BotVersion = identity.BotVersion ?? string.Empty,
            StatusText = _runtime.StatusText ?? string.Empty,
            TimestampUtc = DateTimeOffset.UtcNow,
        };
    }

    private ProcessInfoSnapshot BuildProcessInfo()
    {
        using var process = Process.GetCurrentProcess();
        var identity = GetIdentity();
        DateTime startedUtc;
        try
        {
            startedUtc = process.StartTime.ToUniversalTime();
        }
        catch
        {
            startedUtc = identity.StartedAtUtc.UtcDateTime;
        }

        return new ProcessInfoSnapshot
        {
            ProcessId = Environment.ProcessId,
            ProcessName = process.ProcessName,
            Profile = identity.Profile ?? string.Empty,
            UserRoot = identity.UserRoot ?? string.Empty,
            BaseDirectory = Kernel.BasePath ?? AppContext.BaseDirectory,
            BotVersion = identity.BotVersion ?? string.Empty,
            BridgeVersion = identity.BridgeVersion ?? string.Empty,
            ProtocolVersion = ProtocolConstants.ProtocolVersionLabel,
            ProcessStartedAtUtc = startedUtc,
            BridgeStartedAtUtc = identity.StartedAtUtc,
            WorkingSetBytes = process.WorkingSet64,
            Is64BitProcess = Environment.Is64BitProcess,
            BridgeEnabled = true,
        };
    }

    // ------------------------------------------------------------------ settings

    private static bool UsesPlayerConfig(SettingsGroup group) => group != SettingsGroup.General;

    private SettingsReadResult ReadSettings(SettingsGroup group)
    {
        var usesPlayer = UsesPlayerConfig(group);
        var characterLoaded = Game.Player != null;
        var result = new SettingsReadResult
        {
            CharacterLoaded = characterLoaded,
            ConfigLoaded = !usesPlayer || characterLoaded,
        };

        foreach (var setting in SettingsCatalog.All(group))
        {
            object value = setting.Kind == SettingKind.Bool
                ? ReadBool(setting, usesPlayer)
                : ReadInt(setting, usesPlayer);
            result.Values[setting.Name] = ProtocolJson.ToElement(value) ?? default;
        }

        return result;
    }

    private static bool ReadBool(SettingDescriptor setting, bool usesPlayer)
    {
        try
        {
            return usesPlayer
                ? PlayerConfig.Get(setting.ConfigKey, setting.DefaultBool)
                : GlobalConfig.Get(setting.ConfigKey, setting.DefaultBool);
        }
        catch
        {
            return setting.DefaultBool;
        }
    }

    private static int ReadInt(SettingDescriptor setting, bool usesPlayer)
    {
        try
        {
            var value = usesPlayer
                ? PlayerConfig.Get(setting.ConfigKey, setting.DefaultInt)
                : GlobalConfig.Get(setting.ConfigKey, setting.DefaultInt);
            return Math.Clamp(value, setting.Min, setting.Max);
        }
        catch
        {
            return setting.DefaultInt;
        }
    }

    private BridgeOperationResult UpdateSettings(SettingsGroup group, JsonElement? payload)
    {
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Object)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.InvalidPayload,
                "A payload object with a 'changes' property is required.");
        }

        SettingsUpdateRequest request;
        try
        {
            request = payload.Value.Deserialize<SettingsUpdateRequest>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return BridgeOperationResult.Failure(ErrorCodes.InvalidPayload, "Payload is not valid for this operation.");
        }

        if (request?.Changes == null)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.InvalidPayload,
                "A payload object with a 'changes' property is required.");
        }

        if (request.Changes.Count == 0)
            return BridgeOperationResult.Failure(ErrorCodes.InvalidPayload, "At least one setting change is required.");

        var lookup = SettingsCatalog.GetLookup(group);
        var validated = new List<(SettingDescriptor Setting, object Value)>(request.Changes.Count);

        // Validate everything before applying anything so an update is all-or-nothing.
        foreach (var pair in request.Changes)
        {
            if (string.IsNullOrEmpty(pair.Key) || !lookup.TryGetValue(pair.Key, out var setting))
            {
                return BridgeOperationResult.Failure(
                    ErrorCodes.InvalidPayload,
                    $"Unknown or unsupported setting '{pair.Key}'.");
            }

            var json = pair.Value;
            if (setting.Kind == SettingKind.Bool)
            {
                if (json.ValueKind != JsonValueKind.True && json.ValueKind != JsonValueKind.False)
                {
                    return BridgeOperationResult.Failure(
                        ErrorCodes.InvalidPayload,
                        $"Setting '{setting.Name}' expects a boolean value.");
                }

                validated.Add((setting, json.GetBoolean()));
            }
            else
            {
                if (json.ValueKind != JsonValueKind.Number || !json.TryGetInt32(out var intValue))
                {
                    return BridgeOperationResult.Failure(
                        ErrorCodes.InvalidPayload,
                        $"Setting '{setting.Name}' expects an integer value.");
                }

                if (intValue < setting.Min || intValue > setting.Max)
                {
                    return BridgeOperationResult.Failure(
                        ErrorCodes.InvalidPayload,
                        $"Setting '{setting.Name}' must be between {setting.Min} and {setting.Max}.");
                }

                validated.Add((setting, intValue));
            }
        }

        var usesPlayer = UsesPlayerConfig(group);
        if (usesPlayer && Game.Player == null)
        {
            return BridgeOperationResult.Failure(
                ErrorCodes.CharacterNotLoaded,
                "Character is not loaded. Log in through the Original Bot window before editing skills/protection settings.");
        }

        SettingsUpdateResult updateResult = null;
        _runtime.InvokeOnUi(() =>
        {
            if (usesPlayer && Game.Player == null)
                throw new InvalidOperationException("Character is no longer loaded.");

            foreach (var (setting, value) in validated)
            {
                if (usesPlayer)
                {
                    if (value is bool boolValue)
                        PlayerConfig.Set(setting.ConfigKey, boolValue);
                    else
                        PlayerConfig.Set(setting.ConfigKey, (int)value);
                }
                else
                {
                    if (value is bool boolValue)
                        GlobalConfig.Set(setting.ConfigKey, boolValue);
                    else
                        GlobalConfig.Set(setting.ConfigKey, (int)value);
                }
            }

            if (usesPlayer)
                PlayerConfig.Save();
            else
                GlobalConfig.Save();

            updateResult = new SettingsUpdateResult
            {
                Settings = ReadSettings(group),
                Updated = validated.Select(v => v.Setting.Name).ToArray(),
            };
        });

        _log?.Invoke($"updated {validated.Count} {SettingsCatalog.GroupName(group)} setting(s)");
        return BridgeOperationResult.Success(updateResult);
    }

    // ------------------------------------------------------------------ identity

    private static BridgeIdentity CreateIdentity()
    {
        DateTime startedUtc;
        try
        {
            startedUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        }
        catch
        {
            startedUtc = DateTimeOffset.UtcNow.UtcDateTime;
        }

        return new BridgeIdentity
        {
            ProcessId = Environment.ProcessId,
            Profile = ResolveProfileName(),
            BridgeVersion = ResolveBridgeVersion(),
            BotVersion = ResolveBotVersion(),
            UserRoot = ResolveUserRoot(),
            StartedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(startedUtc, DateTimeKind.Utc)),
            Capabilities = Operations.All,
        };
    }

    private static string ResolveProfileName()
    {
        try
        {
            var fromEnv = Environment.GetEnvironmentVariable(ProtocolConstants.ProfileNameEnvVar);
            if (!string.IsNullOrWhiteSpace(fromEnv))
                return fromEnv.Trim();

            var selected = ProfileManager.SelectedProfile;
            if (!string.IsNullOrWhiteSpace(selected))
                return selected;
        }
        catch
        {
            // fall through
        }

        return "Default";
    }

    private static string ResolveUserRoot()
    {
        try
        {
            var fromEnv = Environment.GetEnvironmentVariable(ProtocolConstants.UserRootEnvVar);
            if (!string.IsNullOrWhiteSpace(fromEnv))
                return fromEnv;
            return Path.Combine(Kernel.BasePath, "User");
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ResolveBridgeVersion()
    {
        try
        {
            var version = typeof(OasisBotBridgeHandler).Assembly.GetName().Version;
            return version == null ? "1.0.0" : version.ToString(3);
        }
        catch
        {
            return "1.0.0";
        }
    }

    private static string ResolveBotVersion()
    {
        try
        {
            var location = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(location) && File.Exists(location))
            {
                var info = FileVersionInfo.GetVersionInfo(location);
                if (!string.IsNullOrWhiteSpace(info.FileVersion))
                    return info.FileVersion.Trim();
            }
        }
        catch
        {
            // fall through
        }

        return ProtocolConstants.TargetBotVersion;
    }
}
