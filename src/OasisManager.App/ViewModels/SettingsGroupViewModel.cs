using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OasisManager.App.Services;
using OasisManager.Shared.Models;
using OasisManager.Shared.Settings;

namespace OasisManager.App.ViewModels;

public sealed class SettingsSectionViewModel
{
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public ObservableCollection<SettingItemViewModel> Items { get; } = new();
}

/// <summary>
/// Backs one custom settings page (General, Skills or Protection). Reads whitelisted settings
/// through the Bridge once connected, commits each edit individually and reverts on rejection.
/// </summary>
public sealed partial class SettingsGroupViewModel : ObservableObject
{
    private const string ConnectMessage =
        "OasisBot is not connected. Click Launch OasisBot in the sidebar; settings appear here automatically once the Bridge is connected.";

    private readonly SettingsGroup _group;
    private readonly Func<bool> _isConnected;
    private readonly Func<bool> _isCharacterLoaded;
    private readonly Func<SettingsGroup, Task<SettingsReadResult>> _read;
    private readonly Func<SettingsGroup, string, object, Task<SettingsUpdateResult>> _update;
    private readonly Action<string, string> _log;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly Dictionary<string, object> _lastGood = new(StringComparer.Ordinal);
    private readonly List<SettingItemViewModel> _allItems = new();

    private bool _available;
    private bool _saving;
    private string _unavailableMessage = ConnectMessage;
    private string _statusMessage = "";
    private string _statusTone = "info";

    public SettingsGroup Group => _group;
    public string GroupId => SettingsCatalog.GroupName(_group);
    public string GroupTitle { get; }
    public string GroupSubtitle { get; }
    public ObservableCollection<SettingsSectionViewModel> Sections { get; } = new();
    public bool UsesCharacter { get; }

    public SettingsGroupViewModel(
        SettingsGroup group,
        Func<bool> isConnected,
        Func<bool> isCharacterLoaded,
        Func<SettingsGroup, Task<SettingsReadResult>> read,
        Func<SettingsGroup, string, object, Task<SettingsUpdateResult>> update,
        Action<string, string> log)
    {
        _group = group;
        _isConnected = isConnected ?? throw new ArgumentNullException(nameof(isConnected));
        _isCharacterLoaded = isCharacterLoaded ?? throw new ArgumentNullException(nameof(isCharacterLoaded));
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _update = update ?? throw new ArgumentNullException(nameof(update));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        UsesCharacter = group != SettingsGroup.General;

        switch (group)
        {
            case SettingsGroup.General:
                GroupTitle = "General";
                GroupSubtitle = "Login-after-disconnect, character, client and queue options. Accounts, credentials, captcha answers, Silkroad folder and client setup stay in the Original Bot page.";
                break;
            case SettingsGroup.Skills:
                GroupTitle = "Skills";
                GroupSubtitle = "Attack, buff, resurrection and mastery switches. Skill lists, order, imbue, pickers and monster filters are only in the Original Bot page.";
                break;
            case SettingsGroup.Protection:
                GroupTitle = "Protection";
                GroupSubtitle = "Recovery, pet, return-to-town and stat-allocation switches. HP/MP/bad-status skill pickers and any option not listed here stay in the Original Bot page.";
                break;
            default:
                GroupTitle = group.ToString();
                GroupSubtitle = "";
                break;
        }

        foreach (var section in SettingsCatalog.GetSections(group))
        {
            var sectionVm = new SettingsSectionViewModel { Title = section.Title, Description = section.Description };
            foreach (var descriptor in section.Settings)
            {
                var item = new SettingItemViewModel(descriptor)
                {
                    Changed = OnItemChanged,
                    ValidationFailed = OnValidationFailed,
                };
                _lastGood[item.Name] = descriptor.DefaultValue;
                _allItems.Add(item);
                sectionVm.Items.Add(item);
            }
            Sections.Add(sectionVm);
        }
    }

    public bool IsAvailable
    {
        get => _available;
        private set
        {
            if (SetProperty(ref _available, value))
                RaiseVisibility();
        }
    }

    public string UnavailableMessage
    {
        get => _unavailableMessage;
        private set => SetProperty(ref _unavailableMessage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }
    }

    public string StatusTone
    {
        get => _statusTone;
        private set => SetProperty(ref _statusTone, value);
    }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public Visibility ContentVisibility => _available ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnavailableVisibility => _available ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StatusVisibility => HasStatus ? Visibility.Visible : Visibility.Collapsed;

    private string CharacterMessage =>
        $"Log in through the Original Bot page first. {GroupTitle} settings are stored per character and load once a character is loaded.";

    private void RaiseVisibility()
    {
        OnPropertyChanged(nameof(ContentVisibility));
        OnPropertyChanged(nameof(UnavailableVisibility));
    }

    /// <summary>Called when the Bridge connection is gone or the session ended.</summary>
    public void SetDisconnected()
    {
        _available = false;
        ApplyEditability();
        UnavailableMessage = ConnectMessage;
        OnPropertyChanged(nameof(IsAvailable));
        RaiseVisibility();
        StatusMessage = "";
    }

    /// <summary>Reloads values from the Bridge. Never throws; updates the page state instead.</summary>
    public async Task LoadAsync()
    {
        if (!_loadGate.Wait(0))
            return;

        try
        {
            if (!_isConnected())
            {
                ShowUnavailable(ConnectMessage);
                return;
            }

            if (UsesCharacter && !_isCharacterLoaded())
            {
                ShowUnavailable(CharacterMessage);
                return;
            }

            SettingsReadResult result;
            try
            {
                result = await _read(_group);
            }
            catch (ManagerException ex)
            {
                if (!_isConnected())
                    ShowUnavailable(ConnectMessage);
                else
                    ShowUnavailable("Settings could not be loaded: " + ex.Message);
                return;
            }

            if (result == null || !result.ConfigLoaded)
            {
                ShowUnavailable(UsesCharacter ? CharacterMessage : ConnectMessage);
                return;
            }

            ApplyReadResult(result);
            UnavailableMessage = "";
            if (_available)
                StatusMessage = "";
            IsAvailable = true;
            ApplyEditability();
        }
        catch (Exception ex)
        {
            _log("WARN", $"{GroupTitle} settings could not be loaded: {ex.Message}");
            ShowUnavailable("Settings could not be loaded: " + ex.Message);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private void ShowUnavailable(string message)
    {
        _available = false;
        UnavailableMessage = message;
        OnPropertyChanged(nameof(IsAvailable));
        RaiseVisibility();
        ApplyEditability();
    }

    private void ApplyReadResult(SettingsReadResult result)
    {
        if (result?.Values == null)
            return;

        foreach (var item in _allItems)
        {
            if (!result.Values.TryGetValue(item.Name, out var element))
                continue;

            object value = null;
            if (item.IsBool && (element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False))
                value = element.GetBoolean();
            else if (item.IsInt && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
                value = number;

            if (value == null)
                continue;

            item.SetFromValue(value);
            _lastGood[item.Name] = value;
        }
    }

    private void OnValidationFailed(SettingItemViewModel item, string message)
    {
        StatusTone = "error";
        StatusMessage = message;
        _log("WARN", $"{GroupTitle}: rejected input for '{item.Name}'. {message}");
    }

    private void OnItemChanged(SettingItemViewModel item, object value)
    {
        _ = ApplyChangeAsync(item, value);
    }

    private async Task ApplyChangeAsync(SettingItemViewModel item, object value)
    {
        if (_saving || !_available || !_isConnected())
        {
            Revert(item);
            return;
        }

        _saving = true;
        ApplyEditability();
        StatusTone = "info";
        StatusMessage = $"Saving '{item.Label}'...";

        try
        {
            var result = await _update(_group, item.Name, value);
            if (result?.Settings != null)
                ApplyReadResult(result.Settings);
            else
                _lastGood[item.Name] = value;

            StatusTone = "success";
            StatusMessage = $"Saved '{item.Label}'.";
            _log("INFO", $"{GroupTitle} setting '{item.Name}' was updated through the Bridge.");
        }
        catch (ManagerException ex)
        {
            Revert(item);
            StatusTone = "error";
            StatusMessage = ex.Message;
            _log("WARN", $"{GroupTitle} setting '{item.Name}' was not saved: {ex.Message}");
        }
        catch (Exception ex)
        {
            Revert(item);
            StatusTone = "error";
            StatusMessage = "Could not save: " + ex.Message;
            _log("ERROR", $"{GroupTitle} setting '{item.Name}' failed: {ex.Message}");
        }
        finally
        {
            _saving = false;
            ApplyEditability();
        }
    }

    private void Revert(SettingItemViewModel item)
    {
        if (_lastGood.TryGetValue(item.Name, out var value))
            item.SetFromValue(value);
        else
            item.SetFromValue(item.DefaultValue);
    }

    private void ApplyEditability()
    {
        var editable = _available && !_saving;
        foreach (var item in _allItems)
            item.IsEditable = editable;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync();
    }
}
