using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using OasisManager.Shared.Settings;

namespace OasisManager.App.ViewModels;

/// <summary>One editable whitelisted setting. Edits are committed immediately through the Bridge.</summary>
public sealed class SettingItemViewModel : ObservableObject
{
    private readonly SettingDescriptor _descriptor;
    private bool _suppress;
    private bool _boolValue;
    private int _intValue;
    private bool _isEditable;

    internal Action<SettingItemViewModel, object> Changed;
    internal Action<SettingItemViewModel, string> ValidationFailed;

    public SettingItemViewModel(SettingDescriptor descriptor)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _boolValue = descriptor.DefaultBool;
        _intValue = descriptor.DefaultInt;
    }

    public string Name => _descriptor.Name;
    public string Label => _descriptor.Label;
    public string Description => _descriptor.Description ?? "";
    public bool HasDescription => !string.IsNullOrWhiteSpace(_descriptor.Description);
    public bool IsBool => _descriptor.Kind == SettingKind.Bool;
    public bool IsInt => _descriptor.Kind == SettingKind.Int;
    public int Min => _descriptor.Min;
    public int Max => _descriptor.Max;
    public string RangeText => $"Allowed: {_descriptor.Min}-{_descriptor.Max}";
    public string ConfigKey => _descriptor.ConfigKey;

    public bool BoolValue
    {
        get => _boolValue;
        set
        {
            if (_suppress || _boolValue == value)
                return;
            _boolValue = value;
            OnPropertyChanged();
            Changed?.Invoke(this, value);
        }
    }

    public string IntText
    {
        get => _intValue.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (_suppress)
                return;

            var text = (value ?? "").Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= _descriptor.Min && parsed <= _descriptor.Max)
            {
                if (parsed != _intValue)
                {
                    _intValue = parsed;
                    OnPropertyChanged();
                    Changed?.Invoke(this, parsed);
                }
                else
                {
                    OnPropertyChanged();
                }
            }
            else
            {
                ValidationFailed?.Invoke(this, $"Enter a whole number between {_descriptor.Min} and {_descriptor.Max}.");
                OnPropertyChanged(); // reverts the text box to the last accepted value
            }
        }
    }

    public bool IsEditable
    {
        get => _isEditable;
        set => SetProperty(ref _isEditable, value);
    }

    /// <summary>Applies a value coming from the Bridge or a revert without firing Changed.</summary>
    public void SetFromValue(object value)
    {
        _suppress = true;
        try
        {
            if (_descriptor.Kind == SettingKind.Bool && value is bool b)
            {
                _boolValue = b;
                OnPropertyChanged(nameof(BoolValue));
            }
            else if (_descriptor.Kind == SettingKind.Int && value is int i)
            {
                _intValue = Math.Clamp(i, _descriptor.Min, _descriptor.Max);
                OnPropertyChanged(nameof(IntText));
            }
        }
        finally
        {
            _suppress = false;
        }
    }

    public object DefaultValue => _descriptor.DefaultValue;
}
