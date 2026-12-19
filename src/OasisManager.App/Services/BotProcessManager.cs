using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Models;
using OasisManager.Shared.Protocol;

namespace OasisManager.App.Services;

public enum BridgeConnectionState
{
    Stopped,
    Starting,
    WaitingForBridge,
    Connected,
    Reconnecting,
    Error,
}

/// <summary>
/// Owns the single active OasisBot session of this Manager: launches the isolated runtime,
/// waits for the authenticated Named Pipe, polls status, reconnects after bridge drops and
/// terminates the launched process tree on stop/shutdown. The token stays in memory only.
/// </summary>
public sealed class BotProcessManager : IAsyncDisposable
{
    private readonly string _installDir;
    private readonly string _dataRoot;
    private readonly Action<Action> _ui;
    private readonly Action<string, string> _log;
    private readonly Func<ManagerSettings> _settingsProvider;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _requestLock = new(1, 1);

    private Process _process;
    private PipeBridgeClient _client;
    private Task _sessionTask;
    private CancellationTokenSource _sessionCts;
    private volatile bool _stopRequested;
    private BridgeConnectionState _state = BridgeConnectionState.Stopped;
    private string _stateMessage = "";
    private string _profileId = "";
    private string _profileName = "";

    public event Action<BridgeConnectionState, string> StateChanged;
    public event Action<StatusSnapshot> SnapshotChanged;
    public event Action<EventMessage> BridgeEvent;
    public event Action<Process> ProcessStarted;
    public event Action<int, bool> SessionEnded;

    public BotProcessManager(string installDir, string dataRoot, Func<ManagerSettings> settingsProvider, Action<Action> ui, Action<string, string> log)
    {
        _installDir = installDir ?? throw new ArgumentNullException(nameof(installDir));
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        _settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public BridgeConnectionState State { get { lock (_gate) return _state; } }
    public string StateMessage { get { lock (_gate) return _stateMessage; } }
    public string CurrentProfileId { get { lock (_gate) return _profileId; } }
    public string CurrentProfileName { get { lock (_gate) return _profileName; } }

    public bool IsProcessRunning
    {
        get
        {
            lock (_gate)
                return _process != null && !SafeHasExited(_process);
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
                return _client != null && _client.IsConnected;
        }
    }

    // ------------------------------------------------------------------ launch

    public async Task<Process> LaunchAsync(ProfileEntry profile)
    {
        if (profile == null)
            throw new ManagerException("Select a profile first.");

        Process existing;
        lock (_gate) existing = _process;
        if (existing != null && !SafeHasExited(existing))
            throw new ManagerException($"OasisBot is already running for profile '{CurrentProfileName}'. Close it before launching another profile.");

        Task previous;
        lock (_gate) previous = _sessionTask;
        if (previous != null && !previous.IsCompleted)
            throw new ManagerException("The previous OasisBot session is still shutting down. Try again in a moment.");

        var settings = _settingsProvider();
        var external = settings?.BotExecutablePath ?? "";
        var spec = await Task.Run(() => BotRuntimePreparer.PrepareLaunch(
            profile.Id, profile.DisplayName, external, _dataRoot, _installDir, msg => _log("INFO", msg))).ConfigureAwait(true);

        var pipeName = "oasisbot-" + Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        Process process;
        try
        {
            AppPaths.EnsureDirectory(Path.Combine(_dataRoot, "logs"));
            var psi = new ProcessStartInfo
            {
                FileName = spec.ExePath,
                WorkingDirectory = spec.WorkingDirectory,
                Arguments = "-p Default",
                UseShellExecute = false,
            };
            psi.Environment[ProtocolConstants.UserRootEnvVar] = spec.UserRoot;
            psi.Environment[ProtocolConstants.PipeNameEnvVar] = pipeName;
            psi.Environment[ProtocolConstants.PipeTokenEnvVar] = token;
            psi.Environment[ProtocolConstants.ProfileNameEnvVar] = profile.DisplayName;
            psi.Environment[ProtocolConstants.LogDirEnvVar] = Path.Combine(_dataRoot, "logs");
            process = Process.Start(psi);
            if (process == null)
                throw new ManagerException("Windows did not start OasisBot.exe.");
        }
        catch (ManagerException)
        {
            throw;
        }
        catch (Win32Exception ex)
        {
            throw new ManagerException("OasisBot could not be started: " + ex.Message + ". Make sure the .NET 8 Desktop Runtime (x86) is installed and the Bot folder is complete.", ex);
        }
        catch (Exception ex)
        {
            throw new ManagerException("OasisBot could not be started: " + ex.Message, ex);
        }

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _process = process;
            _client = null;
            _sessionCts = cts;
            _profileId = profile.Id;
            _profileName = profile.DisplayName;
            _stopRequested = false;
            _sessionTask = null;
        }

        _log("INFO", $"Launched OasisBot for profile '{profile.DisplayName}' (PID {process.Id}, bot source '{spec.BotSourceDir}', {(spec.IsExternal ? "external" : "bundled")}).");
        SetState(BridgeConnectionState.Starting, $"Started OasisBot (PID {process.Id}).");
        _ui(() => ProcessStarted?.Invoke(process));

        var task = Task.Run(() => RunSessionAsync(process, pipeName, token, cts.Token));
        lock (_gate)
        {
            if (ReferenceEquals(_process, process))
                _sessionTask = task;
        }

        return process;
    }

    // ------------------------------------------------------------------ requests

    public Task StartBotAsync() => SendStatusCommandAsync(Operations.SystemStartBot, "startBot");
    public Task StopBotAsync() => SendStatusCommandAsync(Operations.SystemStopBot, "stopBot");

    private async Task SendStatusCommandAsync(string operation, string label)
    {
        var snapshot = await SendAsync<StatusSnapshot>(operation).ConfigureAwait(true);
        if (snapshot != null)
            RaiseSnapshot(snapshot);
        _log("INFO", $"Bridge operation {label} completed.");
    }

    public async Task<T> SendAsync<T>(string operation, object payload = null, int timeoutMs = 12000)
    {
        if (!OperationAllowed(operation))
            throw new ManagerException("This operation is not allowed.");

        PipeBridgeClient client;
        lock (_gate) client = _client;
        if (client == null || !client.IsConnected)
            throw new ManagerException("OasisBot is not connected to the Bridge. Click Launch OasisBot and wait for the connection.");

        await _requestLock.WaitAsync().ConfigureAwait(true);
        try
        {
            return await client.RequestAsync<T>(operation, payload, timeoutMs).ConfigureAwait(true);
        }
        catch (BridgeRequestException ex)
        {
            throw new ManagerException(FriendlyError(ex.Code, ex.Message), ex);
        }
        catch (ManagerException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ManagerException("The request could not be completed: " + ex.Message, ex);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private static bool OperationAllowed(string operation) => Operations.IsAllowed(operation);

    public static string FriendlyError(string code, string fallbackMessage)
    {
        switch (code)
        {
            case ErrorCodes.AgentNotConnected:
                return "Agent server is not connected. Log in through the Original Bot page first.";
            case ErrorCodes.CharacterNotLoaded:
                return "Character is not loaded. Log in through the Original Bot page first.";
            case ErrorCodes.NoBotbase:
                return "No botbase is selected. Choose a botbase in the Original Bot page first.";
            case ErrorCodes.BotAlreadyRunning:
                return "The bot is already running.";
            case ErrorCodes.BotNotRunning:
                return "The bot is not running.";
            case ErrorCodes.NotConnected:
            case ErrorCodes.Disconnected:
                return "The Bridge connection was lost. Wait for it to reconnect or relaunch OasisBot.";
            case ErrorCodes.Timeout:
                return "The request timed out. The bot may be busy; try again.";
            case ErrorCodes.UnsupportedOperation:
                return "This operation is not supported by the installed Bridge.";
            case ErrorCodes.Unauthorized:
            case ErrorCodes.ProtocolMismatch:
                return "The Bridge rejected the Manager connection. Make sure the Bridge and Manager come from the same package.";
            case ErrorCodes.InvalidPayload:
                return string.IsNullOrWhiteSpace(fallbackMessage) ? "The value was rejected by the Bridge." : fallbackMessage;
            default:
                return string.IsNullOrWhiteSpace(fallbackMessage) ? "The Bridge operation failed (" + code + ")." : fallbackMessage;
        }
    }

    // ------------------------------------------------------------------ session loop

    private async Task RunSessionAsync(Process process, string pipeName, string token, CancellationToken ct)
    {
        try
        {
            SetState(BridgeConnectionState.WaitingForBridge, "Waiting for the OasisBot Bridge to come online...");
            PipeBridgeClient client = null;

            while (!ct.IsCancellationRequested && !SafeHasExited(process) && client == null)
            {
                try
                {
                    client = await ConnectOnceAsync(pipeName, token, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    try { await Task.Delay(450, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }

            if (client != null)
            {
                while (!ct.IsCancellationRequested && !SafeHasExited(process))
                {
                    lock (_gate) _client = client;
                    client.EventReceived += OnEventReceived;
                    var pid = SafePid(process);
                    SetState(BridgeConnectionState.Connected, $"Connected to the OasisBot Bridge (PID {pid}).");
                    await RefreshStatusSafeAsync(client, ct).ConfigureAwait(false);

                    while (!ct.IsCancellationRequested && !SafeHasExited(process) && client.IsConnected)
                    {
                        try { await Task.Delay(2000, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        if (!client.IsConnected || SafeHasExited(process))
                            break;
                        await RefreshStatusSafeAsync(client, ct).ConfigureAwait(false);
                    }

                    if (ct.IsCancellationRequested || SafeHasExited(process))
                        break;

                    lock (_gate)
                    {
                        if (ReferenceEquals(_client, client))
                            _client = null;
                    }
                    client.EventReceived -= OnEventReceived;
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;

                    SetState(BridgeConnectionState.Reconnecting, "The Bridge connection was lost. Reconnecting...");
                    while (!ct.IsCancellationRequested && !SafeHasExited(process) && client == null)
                    {
                        try
                        {
                            client = await ConnectOnceAsync(pipeName, token, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception)
                        {
                            try { await Task.Delay(600, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { break; }
                        }
                    }
                }

                if (client != null)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_client, client))
                            _client = null;
                    }
                    client.EventReceived -= OnEventReceived;
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            _log("ERROR", "OasisBot session error: " + ex.GetType().Name + ": " + ex.Message);
            SetState(BridgeConnectionState.Error, "Session error: " + ex.Message);
        }
        finally
        {
            await FinishSessionAsync(process).ConfigureAwait(false);
        }
    }

    private async Task FinishSessionAsync(Process process)
    {
        var requested = _stopRequested;
        var profileName = CurrentProfileName;
        var code = -1;
        try { if (process.HasExited) code = process.ExitCode; } catch { /* ignore */ }

        Process stillRunning = null;
        lock (_gate)
        {
            if (!SafeHasExited(process))
                stillRunning = process;
        }

        if (stillRunning != null)
        {
            // The session loop ended while the process is still alive (e.g. fatal session error).
            // Do not leave an unmanaged bot process behind.
            code = await TerminateProcessAsync(stillRunning).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (ReferenceEquals(_process, process))
            {
                _process = null;
                _client = null;
                _sessionCts = null;
                _sessionTask = null;
            }
        }

        try { process.Dispose(); } catch { /* ignore */ }

        if (requested)
        {
            _log("INFO", $"OasisBot stopped for profile '{profileName}'.");
            SetState(BridgeConnectionState.Stopped, "OasisBot is stopped.");
        }
        else
        {
            _log(code == 0 ? "INFO" : "WARN", $"OasisBot process ended (exit code {code}) for profile '{profileName}'.");
            SetState(BridgeConnectionState.Stopped, $"OasisBot exited (exit code {code}).");
        }

        _ui(() => SessionEnded?.Invoke(code, requested));
    }

    private async Task<int> TerminateProcessAsync(Process process)
    {
        try
        {
            if (!SafeHasExited(process))
            {
                process.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(5000);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            return process.HasExited ? process.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static async Task<PipeBridgeClient> ConnectOnceAsync(string pipeName, string token, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        return await PipeBridgeClient.ConnectAsync(
            pipeName, token, "OasisManager", AppInfo.Version, TimeSpan.FromSeconds(2), timeoutCts.Token).ConfigureAwait(false);
    }

    private async Task RefreshStatusSafeAsync(PipeBridgeClient client, CancellationToken ct)
    {
        try
        {
            StatusSnapshot snapshot;
            await _requestLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                snapshot = await client.RequestAsync<StatusSnapshot>(Operations.SystemStatus, null, 5000, ct).ConfigureAwait(false);
            }
            finally
            {
                _requestLock.Release();
            }

            if (snapshot != null)
                RaiseSnapshot(snapshot);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
        catch (BridgeRequestException)
        {
            // connection lost; the outer loop reconnects
        }
        catch (Exception ex)
        {
            _log("WARN", "Status refresh failed: " + ex.Message);
        }
    }

    private void OnEventReceived(EventMessage evt)
    {
        if (evt == null)
            return;

        string reason = null;
        if (evt.Event == BridgeEvents.ConnectionDisconnected && evt.Payload is JsonElement element &&
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty("reason", out var reasonElement))
        {
            reason = reasonElement.GetString();
        }

        _log("INFO", $"Bridge event: {evt.Event}" + (string.IsNullOrEmpty(reason) ? "" : $" ({reason})"));

        StatusSnapshot snapshot = null;
        if (evt.Event != BridgeEvents.ConnectionDisconnected && evt.Payload is JsonElement payload)
        {
            try { snapshot = payload.Deserialize<StatusSnapshot>(ProtocolJson.Options); }
            catch { /* payload is not a status snapshot */ }
        }

        _ui(() =>
        {
            BridgeEvent?.Invoke(evt);
            if (snapshot != null)
                SnapshotChanged?.Invoke(snapshot);
        });
    }

    private void RaiseSnapshot(StatusSnapshot snapshot)
    {
        _ui(() => SnapshotChanged?.Invoke(snapshot));
    }

    private void SetState(BridgeConnectionState state, string message)
    {
        lock (_gate)
        {
            _state = state;
            _stateMessage = message ?? "";
        }
        _ui(() => StateChanged?.Invoke(state, message ?? ""));
    }

    // ------------------------------------------------------------------ stopping

    /// <summary>Closes and, if needed, kills the launched OasisBot process tree. Safe to call repeatedly.</summary>
    public async Task StopProcessAsync()
    {
        Process process;
        CancellationTokenSource cts;
        Task session;
        lock (_gate)
        {
            process = _process;
            cts = _sessionCts;
            session = _sessionTask;
            _stopRequested = true;
        }

        if (process == null)
            return;

        // First give the bot a chance to close gracefully: the embedder posts WM_CLOSE before this call.
        if (!SafeHasExited(process))
        {
            try { process.CloseMainWindow(); } catch { /* the embedded window is not top-level; WM_CLOSE is posted by the embedder */ }
            if (!await WaitForExitAsync(process, 1800).ConfigureAwait(false))
            {
                try { cts?.Cancel(); } catch { /* ignore */ }
                _log("WARN", "OasisBot did not exit after the close request; terminating its process tree.");
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) { _log("WARN", "Could not terminate OasisBot: " + ex.Message); }
                await WaitForExitAsync(process, 5000).ConfigureAwait(false);
            }
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        PipeBridgeClient client;
        lock (_gate) client = _client;
        if (client != null)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        if (session != null)
        {
            try { await Task.WhenAny(session, Task.Delay(5000)).ConfigureAwait(false); }
            catch { /* ignore */ }
        }
    }

    /// <summary>Synchronous last-resort kill used from crash handlers.</summary>
    public void KillImmediately()
    {
        Process process;
        lock (_gate)
        {
            process = _process;
            try { _sessionCts?.Cancel(); } catch { /* ignore */ }
        }

        if (process != null)
        {
            try
            {
                if (!SafeHasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // ignore
            }
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, int milliseconds)
    {
        try
        {
            if (SafeHasExited(process))
                return true;
            using var cts = new CancellationTokenSource(milliseconds);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return SafeHasExited(process);
        }
    }

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return true; }
    }

    private static int SafePid(Process process)
    {
        try { return process.Id; }
        catch { return 0; }
    }

    public ValueTask DisposeAsync()
    {
        KillImmediately();
        _requestLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
