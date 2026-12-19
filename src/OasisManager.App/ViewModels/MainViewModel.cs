using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OasisManager.App.Dialogs;
using OasisManager.App.Services;
using OasisManager.Shared.Coverage;
using OasisManager.Shared.Models;
using OasisManager.Shared.Protocol;
using OasisManager.Shared.Settings;
using OasisManager.Shared.Updates;

namespace OasisManager.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly string _installDir;
    private readonly string _dataRoot;
    private readonly LogService _log;
    private readonly ProfileStore _store;
    private readonly BotProcessManager _bot;
    private readonly UpdateService _update;

    private BotWindowEmbedder _embedder;
    private ProfileItemViewModel _selectedProfile;
    private StatusSnapshot _lastSnapshot;
    private BridgeConnectionState _bridgeState = BridgeConnectionState.Stopped;
    private string _stateMessage = "";
    private bool _processRunning;
    private string _runningProfileId = "";
    private bool _snapshotInitialized;
    private bool _previousCharacterLoaded;

    private bool _launching;
    private bool _closingSession;
    private bool _botActionBusy;
    private bool _shuttingDown;
    private bool _installingUpdate;

    private string _noticeText = "";
    private string _noticeTone = "info";

    private UpdateStateInfo _updateState;
    private string _updateTitle = "";
    private string _updateDetail = "";
    private string _updateTone = "neutral";
    private bool _canInstallUpdate;
    private bool _canCheckUpdates = true;
    private double _updateProgress;
    private Visibility _updateProgressVisibility = Visibility.Collapsed;

    private string _selectedPageKey = "dashboard";
    private string _logSource = "manager";
    private string _bridgeLogText = "";

    private string _coverageSummaryText = "";
    private string _coverageStatement = "";
    private string _coverageSourceText = "";
    private string _coverageSourceTone = "info";

    private string _effectiveBotSourceText = "";
    private string _botFolderStatusText = "";
    private string _botFolderStatusTone = "success";
    private bool _isUsingExternalBot;
    private bool _hasBotFolderError;

    private DispatcherTimer _startupUpdateTimer;
    private DispatcherTimer _periodicUpdateTimer;
    private DispatcherTimer _bridgeLogTimer;

    public LogService Log => _log;

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();
    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } = new();
    public ObservableCollection<CoverageAreaGroup> CoverageGroups { get; } = new();

    public SettingsGroupViewModel GeneralSettings { get; }
    public SettingsGroupViewModel SkillsSettings { get; }
    public SettingsGroupViewModel ProtectionSettings { get; }

    public event Action<string> PageChanged;
    public event Action ExitRequested;

    public MainViewModel(string installDir, string dataRoot, Action<Action> ui)
    {
        _installDir = installDir ?? throw new ArgumentNullException(nameof(installDir));
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        if (ui == null) throw new ArgumentNullException(nameof(ui));

        _log = new LogService(ui, Path.Combine(_dataRoot, "logs", "manager.log"));
        _store = new ProfileStore(_dataRoot, msg => _log.Info(msg));

        _bot = new BotProcessManager(_installDir, _dataRoot, () => _store.Settings, ui, WriteLog);
        _bot.StateChanged += OnBotStateChanged;
        _bot.SnapshotChanged += OnSnapshotChanged;
        _bot.ProcessStarted += OnProcessStarted;
        _bot.SessionEnded += OnSessionEnded;

        _update = new UpdateService(_dataRoot, _installDir, GetEffectiveBotExePath, ui, WriteLog);
        _update.StateChanged += OnUpdateStateChanged;
        _updateState = _update.Current;
        ApplyUpdateState(_updateState);

        GeneralSettings = new SettingsGroupViewModel(SettingsGroup.General, () => IsConnected, () => IsCharacterLoaded,
            group => _bot.SendAsync<SettingsReadResult>(Operations.GeneralRead),
            (group, name, value) => UpdateSettingAsyncCore(SettingsGroup.General, name, value), WriteLog);
        SkillsSettings = new SettingsGroupViewModel(SettingsGroup.Skills, () => IsConnected, () => IsCharacterLoaded,
            group => _bot.SendAsync<SettingsReadResult>(Operations.SkillsRead),
            (group, name, value) => UpdateSettingAsyncCore(SettingsGroup.Skills, name, value), WriteLog);
        ProtectionSettings = new SettingsGroupViewModel(SettingsGroup.Protection, () => IsConnected, () => IsCharacterLoaded,
            group => _bot.SendAsync<SettingsReadResult>(Operations.ProtectionRead),
            (group, name, value) => UpdateSettingAsyncCore(SettingsGroup.Protection, name, value), WriteLog);

        BuildProfiles();
        BuildNavigation();
        ApplyCoverage(CoverageMatrix.Build(), "Static coverage matrix shipped with the Manager. Connect OasisBot to request the live report from the Bridge.", "info");
        UpdateBotFolderProperties();
    }

    private void WriteLog(string level, string message)
    {
        switch ((level ?? "INFO").ToUpperInvariant())
        {
            case "WARN": _log.Warn(message); break;
            case "ERROR": _log.Error(message); break;
            default: _log.Info(message); break;
        }
    }

    private Task<SettingsUpdateResult> UpdateSettingAsyncCore(SettingsGroup group, string name, object value)
    {
        var operation = group switch
        {
            SettingsGroup.General => Operations.GeneralUpdate,
            SettingsGroup.Skills => Operations.SkillsUpdate,
            SettingsGroup.Protection => Operations.ProtectionUpdate,
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
        var payload = new SettingsUpdateRequest
        {
            Changes = new Dictionary<string, System.Text.Json.JsonElement>
            {
                [name] = ProtocolJson.ToElement(value) ?? default,
            },
        };
        return _bot.SendAsync<SettingsUpdateResult>(operation, payload);
    }

    // ------------------------------------------------------------------ startup / shutdown

    public void Initialize()
    {
        _log.Info($"OasisManager {AppInfo.VersionLabel} starting. Data folder: '{_dataRoot}'. OasisBot target: {AppInfo.TargetBotVersion}.");
        _log.Info($"Loaded {Profiles.Count} profile(s); selected profile '{SelectedProfile?.DisplayName}'.");
        UpdateBotFolderProperties();
        RefreshBridgeLog();

        _startupUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _startupUpdateTimer.Tick += (_, _) =>
        {
            _startupUpdateTimer?.Stop();
            _ = CheckForUpdatesAsync(false);
        };
        _startupUpdateTimer.Start();

        _periodicUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _periodicUpdateTimer.Tick += (_, _) => _ = CheckForUpdatesAsync(false);
        _periodicUpdateTimer.Start();

        _bridgeLogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _bridgeLogTimer.Tick += (_, _) =>
        {
            if (IsBridgeLogSelected && !_shuttingDown)
                RefreshBridgeLog();
        };
        _bridgeLogTimer.Start();
    }

    public void AttachEmbedder(BotWindowEmbedder embedder)
    {
        _embedder = embedder;
        _embedder.StateChanged += OnEmbedderStateChanged;
        UpdateOriginalUiProperties();
    }

    public async Task ShutdownAsync()
    {
        if (_shuttingDown)
            return;
        _shuttingDown = true;
        StopTimers();
        _log.Info("Manager is shutting down; stopping the OasisBot process if one is running.");

        try
        {
            _embedder?.RequestClose();
            await _bot.StopProcessAsync();
            _embedder?.Detach();
        }
        catch (Exception ex)
        {
            _log.Warn("Error while stopping OasisBot: " + ex.Message);
        }

        try { _bot.KillImmediately(); } catch { /* ignore */ }
        _log.Info("Manager shutdown complete.");
    }

    public void CrashShutdown()
    {
        _shuttingDown = true;
        StopTimers();
        try { _bot.KillImmediately(); } catch { /* ignore */ }
    }

    private void StopTimers()
    {
        _startupUpdateTimer?.Stop();
        _periodicUpdateTimer?.Stop();
        _bridgeLogTimer?.Stop();
    }

    // ------------------------------------------------------------------ profiles

    private void BuildProfiles()
    {
        Profiles.Clear();
        foreach (var entry in _store.Settings.Profiles)
            Profiles.Add(new ProfileItemViewModel(entry.Id, entry.DisplayName));

        var selected = _store.SelectedProfile;
        _selectedProfile = Profiles.FirstOrDefault(p => p.Id == selected?.Id) ?? Profiles.FirstOrDefault();
        UpdateProfileStatuses();
        OnPropertyChanged(nameof(SelectedProfile));
        OnPropertyChanged(nameof(CurrentProfileName));
    }

    public ProfileItemViewModel SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (value == null || ReferenceEquals(_selectedProfile, value))
                return;

            if (_processRunning || _launching || _closingSession)
            {
                SetNotice("warn", "Stop the running OasisBot session before switching profiles.");
                OnPropertyChanged(); // reverts the ListBox selection
                return;
            }

            _selectedProfile = value;
            try { _store.SelectProfile(value.Id); }
            catch (ManagerException ex) { SetNotice("error", ex.Message); }
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentProfileName));
            _log.Info($"Selected profile '{value.DisplayName}'.");
        }
    }

    public string CurrentProfileName => _selectedProfile?.DisplayName ?? "—";

    private bool CanEditProfiles() => !_processRunning && !_launching && !_closingSession;

    [RelayCommand(CanExecute = nameof(CanEditProfiles))]
    private void AddProfile()
    {
        var name = InputDialog.Show(Application.Current?.MainWindow, "Add profile", "Profile name", "", "Create");
        if (name == null)
            return;

        try
        {
            var entry = _store.AddProfile(name);
            var vm = new ProfileItemViewModel(entry.Id, entry.DisplayName);
            Profiles.Add(vm);
            SelectedProfile = vm;
            UpdateProfileStatuses();
            SetNotice("success", $"Profile '{entry.DisplayName}' added. Its user data will be stored in '{vm.UserFolder}'.");
        }
        catch (ManagerException ex)
        {
            SetNotice("error", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditProfiles))]
    private void RenameProfile()
    {
        var current = SelectedProfile;
        if (current == null)
            return;
        var name = InputDialog.Show(Application.Current?.MainWindow, "Rename profile", "New name for this profile", current.DisplayName, "Rename");
        if (name == null)
            return;

        try
        {
            _store.RenameProfile(current.Id, name);
            current.UpdateDisplayName(ProfileStore.CleanDisplayName(name));
            UpdateProfileStatuses();
            OnPropertyChanged(nameof(CurrentProfileName));
            SetNotice("success", $"Profile renamed to '{current.DisplayName}'. Its folder and user data were not moved.");
        }
        catch (ManagerException ex)
        {
            SetNotice("error", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditProfiles))]
    private void RemoveProfile()
    {
        var current = SelectedProfile;
        if (current == null)
            return;

        var answer = MessageBox.Show(
            Application.Current?.MainWindow,
            $"Remove profile '{current.DisplayName}' from the Manager list?\n\nIts user data folder will be kept untouched:\n{current.UserFolder}\n\nOasisBot user data is never deleted by the Manager.",
            "Remove profile",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        try
        {
            _store.RemoveProfile(current.Id);
            var entry = _store.SelectedProfile;
            BuildProfiles();
            SetNotice("info", $"Profile '{current.DisplayName}' was removed from the list. Its user data folder at '{current.UserFolder}' was kept untouched.");
        }
        catch (ManagerException ex)
        {
            SetNotice("error", ex.Message);
        }
    }

    private void UpdateProfileStatuses()
    {
        foreach (var profile in Profiles)
        {
            var active = _processRunning && profile.Id == _runningProfileId;
            profile.IsActive = active;
            if (!active)
            {
                profile.StatusText = "Not running";
                profile.StatusTone = "neutral";
                continue;
            }

            if (_bridgeState == BridgeConnectionState.Error)
            {
                profile.StatusText = "Bridge error";
                profile.StatusTone = "error";
            }
            else if (_bridgeState == BridgeConnectionState.Reconnecting)
            {
                profile.StatusText = "Reconnecting…";
                profile.StatusTone = "warning";
            }
            else if (_bridgeState != BridgeConnectionState.Connected || _lastSnapshot == null)
            {
                profile.StatusText = "Starting…";
                profile.StatusTone = "warning";
            }
            else if (_lastSnapshot.BotRunning)
            {
                profile.StatusText = "Running";
                profile.StatusTone = "success";
            }
            else if (_lastSnapshot.CharacterLoaded)
            {
                profile.StatusText = "Connected · bot stopped";
                profile.StatusTone = "info";
            }
            else if (_lastSnapshot.AgentConnected)
            {
                profile.StatusText = "Logged in · loading character";
                profile.StatusTone = "info";
            }
            else
            {
                profile.StatusText = "Connected · awaiting login";
                profile.StatusTone = "warning";
            }
        }
    }

    // ------------------------------------------------------------------ bot session events

    private void OnProcessStarted(Process process)
    {
        _processRunning = true;
        _runningProfileId = _bot.CurrentProfileId;
        _stateMessage = "";
        _snapshotInitialized = false;
        _previousCharacterLoaded = false;
        _lastSnapshot = null;
        _embedder?.Attach(process);
        UpdateComputed();
        UpdateProfileStatuses();
        UpdateOriginalUiProperties();
        NotifyCommands();
    }

    private void OnBotStateChanged(BridgeConnectionState state, string message)
    {
        _bridgeState = state;
        _stateMessage = message ?? "";
        if (state == BridgeConnectionState.Stopped || state == BridgeConnectionState.Error)
        {
            _snapshotInitialized = false;
            _previousCharacterLoaded = false;
            GeneralSettings.SetDisconnected();
            SkillsSettings.SetDisconnected();
            ProtectionSettings.SetDisconnected();
        }
        UpdateComputed();
        UpdateProfileStatuses();
        UpdateOriginalUiProperties();
        NotifyCommands();
    }

    private void OnSnapshotChanged(StatusSnapshot snapshot)
    {
        if (snapshot == null)
            return;
        _lastSnapshot = snapshot;

        if (_bridgeState == BridgeConnectionState.Connected)
        {
            if (!_snapshotInitialized)
            {
                _snapshotInitialized = true;
                _previousCharacterLoaded = snapshot.CharacterLoaded;
                _ = ReloadAllSettingsAsync();
            }
            else if (snapshot.CharacterLoaded != _previousCharacterLoaded)
            {
                _previousCharacterLoaded = snapshot.CharacterLoaded;
                _ = ReloadAllSettingsAsync();
            }
        }

        UpdateComputed();
        UpdateProfileStatuses();
        NotifyCommands();
    }

    private void OnSessionEnded(int exitCode, bool requested)
    {
        _processRunning = false;
        _runningProfileId = "";
        _lastSnapshot = null;
        _snapshotInitialized = false;
        _previousCharacterLoaded = false;
        _bridgeState = BridgeConnectionState.Stopped;
        _stateMessage = "";
        _embedder?.Detach();
        GeneralSettings.SetDisconnected();
        SkillsSettings.SetDisconnected();
        ProtectionSettings.SetDisconnected();

        if (!_shuttingDown)
        {
            if (requested)
                SetNotice("info", "OasisBot was closed.");
            else if (exitCode == 0)
                SetNotice("info", "OasisBot closed (exit code 0).");
            else
                SetNotice("error", $"OasisBot exited unexpectedly (exit code {exitCode}). Check the Logs page; the bot's own log in the Original Bot page has more details.");
        }

        UpdateComputed();
        UpdateProfileStatuses();
        UpdateOriginalUiProperties();
        NotifyCommands();
    }

    private async Task ReloadAllSettingsAsync()
    {
        await GeneralSettings.LoadAsync();
        await SkillsSettings.LoadAsync();
        await ProtectionSettings.LoadAsync();
        if (IsConnected && !_shuttingDown)
            _ = RefreshCoverageAsync(true);
    }

    // ------------------------------------------------------------------ computed session state

    public bool IsProcessRunning => _processRunning;
    public bool IsConnected => _bridgeState == BridgeConnectionState.Connected;
    public bool IsBotRunning => _lastSnapshot?.BotRunning == true;
    public bool IsCharacterLoaded => _lastSnapshot?.CharacterLoaded == true;
    public bool IsAgentConnected => _lastSnapshot?.AgentConnected == true;
    public bool IsGameReady => _lastSnapshot?.GameReady == true;
    public bool IsClientless => _lastSnapshot?.Clientless == true;
    public bool IsSessionActive => _processRunning;

    public string ConnectionStateText => _processRunning
        ? _bridgeState switch
        {
            BridgeConnectionState.Starting => "Starting OasisBot…",
            BridgeConnectionState.WaitingForBridge => "Waiting for the Bridge…",
            BridgeConnectionState.Connected => "Bridge connected",
            BridgeConnectionState.Reconnecting => "Reconnecting…",
            BridgeConnectionState.Error => "Session error",
            _ => "Not launched",
        }
        : "Not launched";

    public string BotStateText
    {
        get
        {
            if (!_processRunning)
                return _bridgeState == BridgeConnectionState.Error ? "Session error" : "Not launched";

            switch (_bridgeState)
            {
                case BridgeConnectionState.Starting:
                    return "Starting OasisBot…";
                case BridgeConnectionState.WaitingForBridge:
                    return "Waiting for the Bridge…";
                case BridgeConnectionState.Reconnecting:
                    return "Reconnecting to the Bridge…";
                case BridgeConnectionState.Error:
                    return "Bridge error";
                case BridgeConnectionState.Connected:
                    if (_lastSnapshot == null)
                        return "Connected…";
                    if (!_lastSnapshot.CharacterLoaded)
                        return _lastSnapshot.AgentConnected ? "Logged in — character not loaded" : "Waiting for login in the Original Bot";
                    if (_lastSnapshot.BotRunning)
                        return "Bot running";
                    return string.IsNullOrWhiteSpace(_lastSnapshot.BotBase) ? "Character loaded — choose a botbase" : "Bot stopped — ready";
                default:
                    return "Not launched";
            }
        }
    }

    public string BotStateTone
    {
        get
        {
            if (!_processRunning)
                return _bridgeState == BridgeConnectionState.Error ? "error" : "neutral";

            switch (_bridgeState)
            {
                case BridgeConnectionState.Error:
                    return "error";
                case BridgeConnectionState.Connected:
                    if (_lastSnapshot == null)
                        return "info";
                    if (_lastSnapshot.BotRunning)
                        return "success";
                    if (_lastSnapshot.CharacterLoaded)
                        return "info";
                    return "warning";
                default:
                    return "warning";
            }
        }
    }

    public string CharacterText => _lastSnapshot == null
        ? "—"
        : _lastSnapshot.CharacterLoaded
            ? (string.IsNullOrWhiteSpace(_lastSnapshot.CharacterName) ? "Loaded" : _lastSnapshot.CharacterName)
            : "Not logged in";

    public string AgentText => !IsConnected ? "—" : IsAgentConnected ? "Connected" : "Not connected";
    public string BotBaseText => string.IsNullOrWhiteSpace(_lastSnapshot?.BotBase) ? "—" : _lastSnapshot.BotBase;
    public string StatusTextLine => string.IsNullOrWhiteSpace(_lastSnapshot?.StatusText) ? "—" : _lastSnapshot.StatusText;
    public string ProcessIdText => _lastSnapshot?.ProcessId > 0 ? _lastSnapshot.ProcessId.ToString() : (_processRunning ? "starting…" : "—");
    public string BotVersionText => string.IsNullOrWhiteSpace(_lastSnapshot?.BotVersion) ? "—" : _lastSnapshot.BotVersion;
    public string BridgeVersionText => string.IsNullOrWhiteSpace(_lastSnapshot?.BridgeVersion) ? "—" : _lastSnapshot.BridgeVersion;
    public string LastUpdateText => _lastSnapshot == null ? "No status received yet" : "Updated " + _lastSnapshot.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
    public string RunningProfileName => _processRunning && !string.IsNullOrEmpty(_runningProfileId)
        ? Profiles.FirstOrDefault(p => p.Id == _runningProfileId)?.DisplayName ?? "—"
        : "—";

    private void UpdateComputed()
    {
        OnPropertyChanged(nameof(IsProcessRunning));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsBotRunning));
        OnPropertyChanged(nameof(IsCharacterLoaded));
        OnPropertyChanged(nameof(IsAgentConnected));
        OnPropertyChanged(nameof(IsGameReady));
        OnPropertyChanged(nameof(IsClientless));
        OnPropertyChanged(nameof(IsSessionActive));
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(BotStateText));
        OnPropertyChanged(nameof(BotStateTone));
        OnPropertyChanged(nameof(CharacterText));
        OnPropertyChanged(nameof(AgentText));
        OnPropertyChanged(nameof(BotBaseText));
        OnPropertyChanged(nameof(StatusTextLine));
        OnPropertyChanged(nameof(ProcessIdText));
        OnPropertyChanged(nameof(BotVersionText));
        OnPropertyChanged(nameof(BridgeVersionText));
        OnPropertyChanged(nameof(LastUpdateText));
        OnPropertyChanged(nameof(RunningProfileName));
    }

    // ------------------------------------------------------------------ bot actions

    private bool CanLaunchBot() => !_launching && !_closingSession && !_processRunning;
    private bool CanCloseBot() => _processRunning && !_closingSession;
    private bool CanRunBotAction() => !_botActionBusy;

    [RelayCommand(CanExecute = nameof(CanLaunchBot))]
    private async Task LaunchBotAsync()
    {
        if (_launching || _processRunning)
            return;
        var profile = SelectedProfile;
        if (profile == null)
        {
            SetNotice("error", "Select a profile first.");
            return;
        }

        _launching = true;
        NotifyCommands();
        try
        {
            _log.Info($"Launching OasisBot for profile '{profile.DisplayName}'...");
            NavigateTo("original-bot");
            SetNotice("info", "Starting OasisBot. Complete any first-run prompt in the embedded Original Bot window, then log in there.");
            await _bot.LaunchAsync(new ProfileEntry { Id = profile.Id, DisplayName = profile.DisplayName });
        }
        catch (ManagerException ex)
        {
            _log.Warn("OasisBot could not be launched: " + ex.Message);
            SetNotice("error", ex.Message);
        }
        catch (Exception ex)
        {
            _log.Error("Unexpected error while launching OasisBot: " + ex.Message);
            SetNotice("error", "OasisBot could not be launched: " + ex.Message);
        }
        finally
        {
            _launching = false;
            UpdateComputed();
            UpdateProfileStatuses();
            NotifyCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCloseBot))]
    private async Task CloseBotAsync()
    {
        if (!_processRunning || _closingSession)
            return;

        _closingSession = true;
        NotifyCommands();
        try
        {
            SetNotice("info", "Closing OasisBot...");
            _embedder?.RequestClose();
            await _bot.StopProcessAsync();
            _embedder?.Detach();
            if (_processRunning)
            {
                _processRunning = false;
                _runningProfileId = "";
                _lastSnapshot = null;
                _bridgeState = BridgeConnectionState.Stopped;
                GeneralSettings.SetDisconnected();
                SkillsSettings.SetDisconnected();
                ProtectionSettings.SetDisconnected();
                if (!_shuttingDown)
                    SetNotice("info", "OasisBot was closed.");
                UpdateComputed();
                UpdateProfileStatuses();
                UpdateOriginalUiProperties();
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Error while closing OasisBot: " + ex.Message);
            SetNotice("error", "OasisBot could not be closed cleanly: " + ex.Message);
        }
        finally
        {
            _closingSession = false;
            NotifyCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunBotAction))]
    private async Task StartBotAsync()
    {
        if (_botActionBusy)
            return;
        if (!_processRunning)
        {
            SetNotice("warn", "OasisBot is not running. Click Launch OasisBot first, then log in through the Original Bot page.");
            return;
        }
        if (!IsConnected)
        {
            SetNotice("warn", "The Manager is not connected to the Bridge yet. Wait for the connection, then try Start bot again.");
            return;
        }

        _botActionBusy = true;
        NotifyCommands();
        try
        {
            await _bot.StartBotAsync();
            SetNotice("success", "Bot started.");
        }
        catch (ManagerException ex)
        {
            _log.Warn("Start bot was rejected: " + ex.Message);
            SetNotice("error", ex.Message);
        }
        catch (Exception ex)
        {
            _log.Error("Start bot failed: " + ex.Message);
            SetNotice("error", "Start bot failed: " + ex.Message);
        }
        finally
        {
            _botActionBusy = false;
            NotifyCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunBotAction))]
    private async Task StopBotAsync()
    {
        if (_botActionBusy)
            return;
        if (!_processRunning)
        {
            SetNotice("warn", "OasisBot is not running.");
            return;
        }
        if (!IsConnected)
        {
            SetNotice("warn", "The Manager is not connected to the Bridge yet. Wait for the connection, then try Stop bot again.");
            return;
        }

        _botActionBusy = true;
        NotifyCommands();
        try
        {
            await _bot.StopBotAsync();
            SetNotice("success", "Bot stopped.");
        }
        catch (ManagerException ex)
        {
            _log.Warn("Stop bot was rejected: " + ex.Message);
            SetNotice("error", ex.Message);
        }
        catch (Exception ex)
        {
            _log.Error("Stop bot failed: " + ex.Message);
            SetNotice("error", "Stop bot failed: " + ex.Message);
        }
        finally
        {
            _botActionBusy = false;
            NotifyCommands();
        }
    }

    // ------------------------------------------------------------------ original UI commands

    public Visibility OriginalHostVisibility => _embedder?.IsHostVisible == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OriginalPlaceholderVisibility => _embedder?.IsHostVisible == true ? Visibility.Collapsed : Visibility.Visible;
    public string OriginalUiStatusText
    {
        get
        {
            if (!_processRunning)
                return "Not launched";
            if (_embedder == null || !_embedder.HasWindow)
                return "Waiting for the OasisBot main window to appear…";
            if (_embedder.IsEmbedded)
                return _embedder.IsHidden ? "Embedded (hidden)" : "Embedded inside this Manager";
            return "Separate window fallback (embedding was not possible)";
        }
    }

    public string OriginalPlaceholderTitle
    {
        get
        {
            if (!_processRunning)
                return "OasisBot is not running";
            if (_embedder == null || !_embedder.HasWindow)
                return "Waiting for the OasisBot main window";
            if (_embedder.IsEmbedded && _embedder.IsHidden)
                return "Original UI is hidden";
            if (_embedder.IsFallback)
                return "Original UI is open in a separate window";
            return "";
        }
    }

    public string OriginalPlaceholderText
    {
        get
        {
            if (!_processRunning)
                return "Click Launch OasisBot in the sidebar. On the first run, finish OasisBot's Silkroad folder prompt and log in through the Original Bot window here. The Manager never types passwords, solves captchas or selects characters for you.";
            if (_embedder == null || !_embedder.HasWindow)
                return "OasisBot is starting. Finish the Silkroad folder prompt or loading screen in the original window. The real main window is embedded here automatically as soon as it appears (the splash screen is never embedded).";
            if (_embedder.IsEmbedded && _embedder.IsHidden)
                return "Click Show Original UI in the sidebar or the button below to bring the embedded OasisBot window back.";
            if (_embedder.IsFallback)
                return "Embedding into the Manager was not possible, so the OasisBot window was minimized. Use Show Original UI / Hide Original UI in the sidebar to show, restore or hide the separate OasisBot window.";
            return "";
        }
    }

    private void UpdateOriginalUiProperties()
    {
        OnPropertyChanged(nameof(OriginalHostVisibility));
        OnPropertyChanged(nameof(OriginalPlaceholderVisibility));
        OnPropertyChanged(nameof(OriginalUiStatusText));
        OnPropertyChanged(nameof(OriginalPlaceholderTitle));
        OnPropertyChanged(nameof(OriginalPlaceholderText));
    }

    private void OnEmbedderStateChanged()
    {
        UpdateOriginalUiProperties();
        NotifyCommands();
    }

    [RelayCommand]
    private void OpenOriginalUi()
    {
        NavigateTo("original-bot");
        _embedder?.ShowOriginal();
        UpdateOriginalUiProperties();
    }

    [RelayCommand]
    private void ShowOriginalUi()
    {
        NavigateTo("original-bot");
        _embedder?.ShowOriginal();
        UpdateOriginalUiProperties();
    }

    [RelayCommand]
    private void HideOriginalUi()
    {
        _embedder?.HideOriginal();
        UpdateOriginalUiProperties();
    }

    // ------------------------------------------------------------------ navigation

    private void BuildNavigation()
    {
        NavigationItems.Clear();
        AddNav("dashboard", "Dashboard", "\uE80F");
        AddNav("general", "General", "\uE713");
        AddNav("skills", "Skills", "\uE945");
        AddNav("protection", "Protection", "\uEA18");
        AddNav("logs", "Logs", "\uE8A5");
        AddNav("coverage", "Coverage", "\uE9D5");
        AddNav("original-bot", "Original Bot", "\uE8A7");
        AddNav("settings", "Settings", "\uE115");
        SetSelectedNav(_selectedPageKey);
    }

    private void AddNav(string key, string title, string glyph)
    {
        NavigationItems.Add(new NavigationItemViewModel { Key = key, Title = title, Glyph = glyph });
    }

    private void SetSelectedNav(string key)
    {
        foreach (var item in NavigationItems)
            item.IsSelected = item.Key == key;
    }

    public string SelectedPageKey => _selectedPageKey;

    [RelayCommand]
    private void Navigate(string key) => NavigateTo(key);

    public void NavigateTo(string key)
    {
        if (NavigationItems.All(n => n.Key != key))
            return;

        _selectedPageKey = key;
        SetSelectedNav(key);
        OnPropertyChanged(nameof(SelectedPageKey));
        PageChanged?.Invoke(key);

        switch (key)
        {
            case "general":
                _ = GeneralSettings.LoadAsync();
                break;
            case "skills":
                _ = SkillsSettings.LoadAsync();
                break;
            case "protection":
                _ = ProtectionSettings.LoadAsync();
                break;
            case "coverage":
                _ = RefreshCoverageAsync(true);
                break;
            case "logs":
                if (IsBridgeLogSelected)
                    RefreshBridgeLog();
                break;
        }
    }

    // ------------------------------------------------------------------ notices

    public string NoticeText
    {
        get => _noticeText;
        private set => SetProperty(ref _noticeText, value);
    }

    public string NoticeTone
    {
        get => _noticeTone;
        private set => SetProperty(ref _noticeTone, value);
    }

    public bool HasNotice => !string.IsNullOrWhiteSpace(_noticeText);
    public Visibility NoticeVisibility => HasNotice ? Visibility.Visible : Visibility.Collapsed;

    public void SetNotice(string tone, string text)
    {
        if (_shuttingDown)
            return;
        NoticeTone = string.IsNullOrWhiteSpace(tone) ? "info" : tone;
        NoticeText = text ?? "";
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(NoticeVisibility));
    }

    [RelayCommand]
    private void DismissNotice()
    {
        NoticeText = "";
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(NoticeVisibility));
    }

    // ------------------------------------------------------------------ coverage

    public string CoverageSummaryText
    {
        get => _coverageSummaryText;
        private set => SetProperty(ref _coverageSummaryText, value);
    }

    public string CoverageStatement
    {
        get => _coverageStatement;
        private set => SetProperty(ref _coverageStatement, value);
    }

    public string CoverageSourceText
    {
        get => _coverageSourceText;
        private set => SetProperty(ref _coverageSourceText, value);
    }

    public string CoverageSourceTone
    {
        get => _coverageSourceTone;
        private set => SetProperty(ref _coverageSourceTone, value);
    }

    private void ApplyCoverage(CoverageReport report, string sourceText, string sourceTone)
    {
        if (report == null)
            return;
        CoverageGroups.Clear();
        foreach (var entry in report.Entries ?? new List<CoverageEntry>())
        {
            var row = CoverageRowViewModel.From(entry);
            var group = CoverageGroups.FirstOrDefault(g => g.Area == row.Area);
            if (group == null)
            {
                group = new CoverageAreaGroup { Area = row.Area };
                CoverageGroups.Add(group);
            }
            group.Entries.Add(row);
        }
        CoverageSummaryText = $"{report.CustomCount} custom  ·  {report.PartialCount} partial  ·  {report.OriginalOnlyCount} original-UI-only";
        CoverageStatement = report.Statement ?? "";
        CoverageSourceText = sourceText;
        CoverageSourceTone = sourceTone;
    }

    private async Task RefreshCoverageAsync(bool preferBridge)
    {
        if (preferBridge && IsConnected)
        {
            try
            {
                var report = await _bot.SendAsync<CoverageReport>(Operations.CoverageReport);
                if (report != null)
                {
                    ApplyCoverage(report, "Live coverage report requested from the connected Bridge (backed by the same hand-maintained matrix).", "success");
                    return;
                }
            }
            catch (Exception ex)
            {
                _log.Warn("Coverage report could not be requested from the Bridge: " + ex.Message);
            }
        }

        ApplyCoverage(CoverageMatrix.Build(), "Static coverage matrix shipped with the Manager. Connect OasisBot to request the live report from the Bridge.", "info");
    }

    // ------------------------------------------------------------------ logs

    public bool IsManagerLogSelected => _logSource == "manager";
    public bool IsBridgeLogSelected => _logSource == "bridge";
    public Visibility ManagerLogVisibility => IsManagerLogSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BridgeLogVisibility => IsBridgeLogSelected ? Visibility.Visible : Visibility.Collapsed;

    public string BridgeLogText
    {
        get => _bridgeLogText;
        private set => SetProperty(ref _bridgeLogText, value);
    }

    public string LogSourceText => IsManagerLogSelected
        ? "Manager activity log (live). Written to logs\\manager.log in the data folder."
        : "Bridge operational log (OasisBot side). Refreshes every 2 seconds; written to logs\\bridge.log.";

    private void RefreshBridgeLog()
    {
        var path = Path.Combine(_dataRoot, "logs", "bridge.log");
        string text;
        try
        {
            text = File.Exists(path)
                ? string.Join(Environment.NewLine, LogService.ReadTailLines(path, 800))
                : "No Bridge log exists yet. It is written by OasisBot when it runs with the Bridge plugin loaded.";
        }
        catch (Exception ex)
        {
            text = "Could not read the Bridge log: " + ex.Message;
        }

        if (!string.Equals(_bridgeLogText, text, StringComparison.Ordinal))
            BridgeLogText = text;
    }

    [RelayCommand]
    private void ShowManagerLog() => SetLogSource("manager");

    [RelayCommand]
    private void ShowBridgeLog() => SetLogSource("bridge");

    private void SetLogSource(string source)
    {
        _logSource = source;
        if (source == "bridge")
            RefreshBridgeLog();
        OnPropertyChanged(nameof(IsManagerLogSelected));
        OnPropertyChanged(nameof(IsBridgeLogSelected));
        OnPropertyChanged(nameof(ManagerLogVisibility));
        OnPropertyChanged(nameof(BridgeLogVisibility));
        OnPropertyChanged(nameof(LogSourceText));
    }

    [RelayCommand]
    private void RefreshLogs()
    {
        if (IsBridgeLogSelected)
        {
            RefreshBridgeLog();
            return;
        }
        OnPropertyChanged(nameof(LogSourceText));
    }

    [RelayCommand]
    private void OpenLogsFolder() => OpenFolder(Path.Combine(_dataRoot, "logs"));

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(_dataRoot);

    [RelayCommand]
    private void OpenRepository()
    {
        try { Process.Start(new ProcessStartInfo(AppInfo.RepositoryUrl) { UseShellExecute = true }); }
        catch (Exception ex) { SetNotice("warn", "Could not open the browser: " + ex.Message); }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetNotice("warn", "Could not open the folder: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ updates

    public string UpdateTitle
    {
        get => _updateTitle;
        private set => SetProperty(ref _updateTitle, value);
    }

    public string UpdateDetail
    {
        get => _updateDetail;
        private set => SetProperty(ref _updateDetail, value);
    }

    public string UpdateTone
    {
        get => _updateTone;
        private set => SetProperty(ref _updateTone, value);
    }

    public bool CanInstallUpdate
    {
        get => _canInstallUpdate;
        private set => SetProperty(ref _canInstallUpdate, value);
    }

    public bool CanCheckUpdates
    {
        get => _canCheckUpdates;
        private set => SetProperty(ref _canCheckUpdates, value);
    }

    public double UpdateProgress
    {
        get => _updateProgress;
        private set => SetProperty(ref _updateProgress, value);
    }

    public Visibility UpdateProgressVisibility
    {
        get => _updateProgressVisibility;
        private set => SetProperty(ref _updateProgressVisibility, value);
    }

    public string CurrentVersionText => AppInfo.VersionLabel;
    public string BuiltAtText => string.IsNullOrWhiteSpace(AppInfo.BuiltAtUtc) ? "Unknown (local build)" : AppInfo.BuiltAtUtc;
    public string TargetBotText => $"OasisBot {AppInfo.TargetBotVersion} Portable";
    public string RepositoryText => AppInfo.RepositoryUrl;

    private void OnUpdateStateChanged(UpdateStateInfo state)
    {
        _updateState = state;
        ApplyUpdateState(state);
    }

    private void ApplyUpdateState(UpdateStateInfo state)
    {
        state ??= new UpdateStateInfo();
        UpdateTitle = state.Title;
        UpdateDetail = state.Detail;
        UpdateTone = state.Status switch
        {
            UpdateStatus.Available => "info",
            UpdateStatus.UpToDate => "success",
            UpdateStatus.Error => "error",
            UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Installing => "warning",
            _ => "neutral",
        };
        UpdateProgress = Math.Max(0, Math.Min(100, state.ProgressPercent));
        UpdateProgressVisibility = state.Status is UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Installing
            ? Visibility.Visible
            : Visibility.Collapsed;
        var available = state.CanInstall && !_installingUpdate;
        if (CanInstallUpdate != available)
            CanInstallUpdate = available;
        var canCheck = !state.IsBusy && !_installingUpdate;
        if (CanCheckUpdates != canCheck)
            CanCheckUpdates = canCheck;
        CheckNowCommand.NotifyCanExecuteChanged();
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    private bool CanCheckNow() => !_installingUpdate && !(_updateState?.IsBusy ?? false);
    private bool CanInstallUpdateNow() => !_installingUpdate && (_updateState?.CanInstall ?? false);

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (manual)
            _log.Info("Manual update check requested.");
        var state = await _update.CheckAsync();
        if (!manual || _shuttingDown)
            return;

        switch (state.Status)
        {
            case UpdateStatus.UpToDate:
                SetNotice("success", $"You are up to date (version {AppInfo.Version}).");
                break;
            case UpdateStatus.Available:
                SetNotice("info", $"Update {state.Manifest?.Version} is available. Click 'Install update and restart' in the sidebar.");
                break;
            case UpdateStatus.Error:
                SetNotice("warn", "Update check failed: " + state.Detail);
                break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private async Task CheckNowAsync()
    {
        await CheckForUpdatesAsync(true);
    }

    [RelayCommand(CanExecute = nameof(CanInstallUpdateNow))]
    private async Task InstallUpdateAsync()
    {
        if (_installingUpdate)
            return;
        _installingUpdate = true;
        NotifyUpdateCommands();
        try
        {
            _log.Info("Install update requested from the sidebar.");
            var started = await _update.InstallAsync();
            if (started)
            {
                SetNotice("info", "Update verified. The Manager will close now, apply the update and restart automatically.");
                _log.Info("Manager is closing so the updater can apply the update.");
                ExitRequested?.Invoke();
            }
            else
            {
                var state = _update.Current;
                SetNotice("error", "Update failed: " + state.Detail);
                _log.Error("Update failed: " + state.Detail);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Update failed: " + ex.Message);
            SetNotice("error", "Update failed: " + ex.Message);
        }
        finally
        {
            _installingUpdate = false;
            NotifyUpdateCommands();
        }
    }

    private void NotifyUpdateCommands()
    {
        var available = (_updateState?.CanInstall ?? false) && !_installingUpdate;
        if (CanInstallUpdate != available)
            CanInstallUpdate = available;
        CheckNowCommand.NotifyCanExecuteChanged();
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ settings page / bot folder

    public string DataRootText => _dataRoot;
    public string InstallDirText => _installDir;
    public string BotFolderModeText => _isUsingExternalBot ? "External OasisBot 2.10.1 folder" : "Bundled Bot folder (default)";
    public string EffectiveBotSourceText
    {
        get => _effectiveBotSourceText;
        private set => SetProperty(ref _effectiveBotSourceText, value);
    }

    public string BotFolderStatusText
    {
        get => _botFolderStatusText;
        private set => SetProperty(ref _botFolderStatusText, value);
    }

    public string BotFolderStatusTone
    {
        get => _botFolderStatusTone;
        private set => SetProperty(ref _botFolderStatusTone, value);
    }

    public bool IsUsingExternalBot
    {
        get => _isUsingExternalBot;
        private set => SetProperty(ref _isUsingExternalBot, value);
    }

    public bool HasBotFolderError
    {
        get => _hasBotFolderError;
        private set => SetProperty(ref _hasBotFolderError, value);
    }

    private void UpdateBotFolderProperties()
    {
        var external = _store.Settings.BotExecutablePath ?? "";
        if (BotRuntimePreparer.TryResolveBotSource(external, _installDir, out var source, out var isExternal, out var error))
        {
            EffectiveBotSourceText = source;
            IsUsingExternalBot = isExternal;
            HasBotFolderError = false;
            BotFolderStatusText = $"Valid OasisBot {AppInfo.TargetBotVersion} folder. " + (isExternal
                ? "The Manager copies its Bridge plugin files into this folder's Data\\Plugins when launching."
                : "This is the Bot folder shipped inside the Manager package.");
            BotFolderStatusTone = "success";
        }
        else
        {
            EffectiveBotSourceText = string.IsNullOrWhiteSpace(external) ? Path.Combine(_installDir, "Bot") : external;
            IsUsingExternalBot = !string.IsNullOrWhiteSpace(external);
            HasBotFolderError = true;
            BotFolderStatusText = error;
            BotFolderStatusTone = "error";
        }

        OnPropertyChanged(nameof(BotFolderModeText));
        OnPropertyChanged(nameof(BotFolderModeText));
    }

    private string GetEffectiveBotExePath()
    {
        var external = _store.Settings.BotExecutablePath ?? "";
        if (BotRuntimePreparer.TryResolveBotSource(external, _installDir, out var source, out _, out _))
            return Path.Combine(source, "OasisBot.exe");
        return "";
    }

    [RelayCommand]
    private void ChooseBotFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select the OasisBot 2.10.1 Portable folder (contains OasisBot.exe)",
            Multiselect = false,
        };
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true)
            return;

        var folder = dialog.FolderName;
        if (!BotRuntimePreparer.ValidateBotDirectory(folder, out var error))
        {
            SetNotice("error", error);
            _log.Warn("Rejected external OasisBot folder: " + error);
            return;
        }

        try
        {
            _store.SetBotExecutablePath(folder);
            UpdateBotFolderProperties();
            _log.Info($"External OasisBot folder set to '{folder}'.");
            SetNotice("success", _processRunning
                ? "External OasisBot folder saved. It will be used the next time you launch OasisBot."
                : "External OasisBot folder saved and validated.");
        }
        catch (Exception ex)
        {
            SetNotice("error", "Could not save the folder: " + ex.Message);
        }
    }

    [RelayCommand]
    private void ResetBotFolder()
    {
        try
        {
            _store.SetBotExecutablePath("");
            UpdateBotFolderProperties();
            _log.Info("Reset the OasisBot folder to the bundled Bot folder.");
            SetNotice("success", "Using the bundled Bot folder.");
        }
        catch (Exception ex)
        {
            SetNotice("error", "Could not reset the folder: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ command notifications

    private void NotifyCommands()
    {
        AddProfileCommand.NotifyCanExecuteChanged();
        RenameProfileCommand.NotifyCanExecuteChanged();
        RemoveProfileCommand.NotifyCanExecuteChanged();
        LaunchBotCommand.NotifyCanExecuteChanged();
        CloseBotCommand.NotifyCanExecuteChanged();
        StartBotCommand.NotifyCanExecuteChanged();
        StopBotCommand.NotifyCanExecuteChanged();
    }
}
