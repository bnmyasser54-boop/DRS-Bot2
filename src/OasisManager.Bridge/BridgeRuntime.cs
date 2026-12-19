using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using OasisManager.Shared.Protocol;
using RSBot.Core;
using RSBot.Core.Event;

namespace OasisManager.Bridge;

/// <summary>
/// Wires the OasisBot 2.10.1 events and the Bridge server together. All failures are contained
/// so the plugin can never prevent OasisBot from starting or running.
/// </summary>
internal sealed class BridgeRuntime
{
    private readonly object _gate = new();
    private BridgeServerHost _host;
    private OasisBotBridgeHandler _handler;
    private SynchronizationContext _uiContext;
    private volatile string _statusText = string.Empty;
    private bool _started;

    internal string StatusText => _statusText;

    /// <summary>
    /// Starts the authenticated Named Pipe server when OASISBOT_BRIDGE_PIPE and
    /// OASISBOT_BRIDGE_TOKEN are present. Without them the Bridge stays completely disabled.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
        }

        try
        {
            var pipeName = Environment.GetEnvironmentVariable(ProtocolConstants.PipeNameEnvVar);
            var token = Environment.GetEnvironmentVariable(ProtocolConstants.PipeTokenEnvVar);

            if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrEmpty(token))
            {
                // Safe disable: without both values the Bridge does nothing at all.
                BridgeLog.Write(
                    $"bridge disabled: {ProtocolConstants.PipeNameEnvVar} and/or {ProtocolConstants.PipeTokenEnvVar} is not set");
                return;
            }

            _uiContext = SynchronizationContext.Current;
            _handler = new OasisBotBridgeHandler(this, BridgeLog.Write);
            SubscribeBotEvents();

            var host = new BridgeServerHost(pipeName.Trim(), token, _handler, BridgeLog.Write);
            _host = host;
            host.Start();
            BridgeLog.Write(
                $"bridge enabled: protocol {ProtocolConstants.Version}, pipe '{pipeName.Trim()}', bot {_handler.GetIdentity().BotVersion}, bridge {_handler.GetIdentity().BridgeVersion}");
        }
        catch (Exception ex)
        {
            BridgeLog.Write("bridge disabled after startup error: " + ex.GetType().Name + ": " + ex.Message);
            try
            {
                _host?.Dispose();
            }
            catch
            {
                // ignore
            }

            _host = null;
        }
    }

    private void SubscribeBotEvents()
    {
        EventManager.SubscribeEvent("OnStartBot", new Action(OnBotStarted));
        EventManager.SubscribeEvent("OnStopBot", new Action(OnBotStopped));
        EventManager.SubscribeEvent("OnAgentServerConnected", new Action(OnAgentServerConnected));
        EventManager.SubscribeEvent("OnAgentServerDisconnected", new Action(OnAgentServerDisconnected));
        EventManager.SubscribeEvent("OnExitClient", new Action(OnExitClient));
        EventManager.SubscribeEvent("OnChangeStatusText", new Action<string>(OnStatusTextChanged));
    }

    /// <summary>Called by OasisBot (Main.OnLoadCharacter → plugin.OnLoadCharacter) when a character loads.</summary>
    public void OnCharacterLoaded()
    {
        try
        {
            BridgeLog.Write("character loaded event");
            PublishStatus(BridgeEvents.CharacterLoaded);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnBotStarted()
    {
        try
        {
            BridgeLog.Write("bot started event");
            PublishStatus(BridgeEvents.BotStarted);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnBotStopped()
    {
        try
        {
            BridgeLog.Write("bot stopped event");
            PublishStatus(BridgeEvents.BotStopped);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnAgentServerConnected()
    {
        try
        {
            PublishStatus(BridgeEvents.StatusChanged);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnAgentServerDisconnected()
    {
        try
        {
            _host?.PublishEvent(BridgeEvents.ConnectionDisconnected, new { reason = "agent server disconnected" });
            PublishStatus(BridgeEvents.StatusChanged);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnExitClient()
    {
        try
        {
            _host?.PublishEvent(BridgeEvents.ConnectionDisconnected, new { reason = "game client exited" });
            PublishStatus(BridgeEvents.StatusChanged);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void OnStatusTextChanged(string text)
    {
        _statusText = text ?? string.Empty;
        try
        {
            PublishStatus(BridgeEvents.StatusChanged);
        }
        catch
        {
            // ignore event failures
        }
    }

    private void PublishStatus(string eventName)
    {
        var handler = _handler;
        if (handler == null)
            return;
        _host?.PublishEvent(eventName, handler.BuildStatus());
    }

    /// <summary>
    /// Runs a bot action on OasisBot's UI thread when a Windows Forms synchronization context is
    /// available. OasisBot's bot state and WinForms views are designed for the UI thread.
    /// </summary>
    public void InvokeOnUi(Action action)
    {
        var context = _uiContext;
        if (context == null || ReferenceEquals(SynchronizationContext.Current, context))
        {
            action();
            return;
        }

        Exception error = null;
        using var completed = new ManualResetEventSlim(false);
        context.Post(
            _ =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    completed.Set();
                }
            },
            null);

        if (!completed.Wait(TimeSpan.FromSeconds(12)))
            throw new TimeoutException("The OasisBot UI thread did not respond in time.");

        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }
}
