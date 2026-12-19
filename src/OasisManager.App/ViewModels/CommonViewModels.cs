using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OasisManager.Shared.Coverage;

namespace OasisManager.App.ViewModels;

public sealed class ProfileItemViewModel : ObservableObject
{
    private string _statusText = "Not running";
    private string _statusTone = "neutral";
    private bool _isActive;

    public string Id { get; private set; }
    public string DisplayName { get; private set; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Trim().Substring(0, 1).ToUpperInvariant();
    public string UserFolder => System.IO.Path.Combine(AppPaths_ProfilesDir, Id, "User");

    private static string AppPaths_ProfilesDir => Services.AppPaths.ProfilesDir;

    public ProfileItemViewModel(string id, string displayName)
    {
        Id = id;
        DisplayName = displayName;
    }

    public void UpdateDisplayName(string displayName)
    {
        DisplayName = displayName;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(UserFolder));
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string StatusTone
    {
        get => _statusTone;
        set => SetProperty(ref _statusTone, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

public sealed class NavigationItemViewModel : ObservableObject
{
    private bool _isSelected;

    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    public string Glyph { get; init; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class CoverageRowViewModel
{
    public string Area { get; init; } = "";
    public string Feature { get; init; } = "";
    public string Status { get; init; } = "";
    public string StatusLabel { get; init; } = "";
    public string Details { get; init; } = "";

    public static CoverageRowViewModel From(CoverageEntry entry)
    {
        var status = (entry.Status ?? "").Trim().ToLowerInvariant();
        return new CoverageRowViewModel
        {
            Area = entry.Area ?? "",
            Feature = entry.Feature ?? "",
            Status = status,
            StatusLabel = status switch
            {
                CoverageStatus.Custom => "Custom",
                CoverageStatus.Partial => "Partial",
                CoverageStatus.OriginalOnly => "Original UI only",
                _ => status,
            },
            Details = entry.Details ?? "",
        };
    }
}

public sealed class CoverageAreaGroup
{
    public string Area { get; init; } = "";
    public ObservableCollection<CoverageRowViewModel> Entries { get; } = new();
}
