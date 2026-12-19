using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using OasisManager.Shared.Protocol;

namespace OasisManager.App.Services;

/// <summary>Raised for user-facing problems; the Message is shown directly in the UI.</summary>
public sealed class ManagerException : Exception
{
    public ManagerException(string message, Exception inner = null) : base(message, inner) { }
}

public sealed class ProfileEntry
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ManagerSettings
{
    public List<ProfileEntry> Profiles { get; set; } = new();
    public string SelectedProfileId { get; set; } = "";
    /// <summary>Optional external OasisBot 2.10.1 folder. Empty means use the bundled Bot folder.</summary>
    public string BotExecutablePath { get; set; } = "";
}

/// <summary>
/// Persists Manager settings under %LOCALAPPDATA%\OasisManager\manager-settings.json.
/// Removing a profile only removes it from this list; the profile's User folder is never deleted.
/// </summary>
public sealed class ProfileStore
{
    private static readonly Regex SafeIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _dataRoot;
    private readonly string _settingsFile;
    private readonly Action<string> _log;

    public ManagerSettings Settings { get; private set; } = new();

    public ProfileStore(string dataRoot = null, Action<string> log = null)
    {
        _dataRoot = dataRoot ?? AppPaths.DataRoot;
        _settingsFile = Path.Combine(_dataRoot, "manager-settings.json");
        _log = log;
        Load();
    }

    public string DataRoot => _dataRoot;

    public ProfileEntry SelectedProfile => Settings.Profiles.FirstOrDefault(p => p.Id == Settings.SelectedProfileId) ?? Settings.Profiles.FirstOrDefault();

    private void Load()
    {
        ManagerSettings loaded = null;
        if (File.Exists(_settingsFile))
        {
            try
            {
                loaded = JsonSerializer.Deserialize<ManagerSettings>(File.ReadAllText(_settingsFile), JsonOptions);
            }
            catch (Exception ex)
            {
                var backup = Path.Combine(_dataRoot, "manager-settings.corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                try { File.Copy(_settingsFile, backup, true); } catch { /* best effort */ }
                _log?.Invoke($"Manager settings file was unreadable ({ex.GetType().Name}); kept a copy at '{backup}' and started with defaults. Existing profile data was not touched.");
                loaded = null;
            }
        }

        loaded ??= new ManagerSettings();
        loaded.Profiles ??= new List<ProfileEntry>();
        loaded.BotExecutablePath ??= "";

        var cleaned = new List<ProfileEntry>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in loaded.Profiles)
        {
            if (entry == null)
                continue;
            var display = CleanDisplayName(entry.DisplayName);
            if (string.IsNullOrEmpty(display))
                display = "Profile";
            var id = entry.Id ?? "";
            if (!SafeIdPattern.IsMatch(id) || usedIds.Contains(id) || IsReservedStem(id))
                id = CreateUniqueId(display, usedIds);
            usedIds.Add(id);
            cleaned.Add(new ProfileEntry
            {
                Id = id,
                DisplayName = display,
                CreatedAtUtc = entry.CreatedAtUtc == default ? DateTimeOffset.UtcNow : entry.CreatedAtUtc,
            });
        }

        if (cleaned.Count == 0)
            cleaned.Add(new ProfileEntry { Id = "Default", DisplayName = "Default", CreatedAtUtc = DateTimeOffset.UtcNow });

        loaded.Profiles = cleaned;
        if (cleaned.All(p => p.Id != loaded.SelectedProfileId))
            loaded.SelectedProfileId = cleaned[0].Id;

        Settings = loaded;
        if (!File.Exists(_settingsFile))
            Save();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(_dataRoot);
            var temp = _settingsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Settings, JsonOptions));
            File.Move(temp, _settingsFile, true);
        }
        catch (Exception ex)
        {
            throw new ManagerException("Could not save Manager settings to '" + _settingsFile + "': " + ex.Message, ex);
        }
    }

    public ProfileEntry AddProfile(string displayName)
    {
        var display = CleanDisplayName(displayName);
        if (string.IsNullOrEmpty(display))
            throw new ManagerException("Enter a profile name (1-50 characters).");
        if (Settings.Profiles.Any(p => string.Equals(p.DisplayName, display, StringComparison.OrdinalIgnoreCase)))
            throw new ManagerException($"A profile named '{display}' already exists.");

        var usedIds = new HashSet<string>(Settings.Profiles.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        var id = CreateUniqueId(display, usedIds);
        var entry = new ProfileEntry { Id = id, DisplayName = display, CreatedAtUtc = DateTimeOffset.UtcNow };
        Settings.Profiles.Add(entry);
        Save();
        _log?.Invoke($"Profile '{display}' added (folder: {Path.Combine(_dataRoot, "Profiles", id)}).");
        return entry;
    }

    public void RenameProfile(string id, string newDisplayName)
    {
        var entry = Settings.Profiles.FirstOrDefault(p => p.Id == id);
        if (entry == null)
            throw new ManagerException("The profile was not found.");
        var display = CleanDisplayName(newDisplayName);
        if (string.IsNullOrEmpty(display))
            throw new ManagerException("Enter a profile name (1-50 characters).");
        if (Settings.Profiles.Any(p => p.Id != id && string.Equals(p.DisplayName, display, StringComparison.OrdinalIgnoreCase)))
            throw new ManagerException($"A profile named '{display}' already exists.");
        if (string.Equals(entry.DisplayName, display, StringComparison.Ordinal))
            return;

        var old = entry.DisplayName;
        entry.DisplayName = display;
        Save();
        _log?.Invoke($"Profile '{old}' renamed to '{display}'; folder '{entry.Id}' and its user data are unchanged.");
    }

    public void RemoveProfile(string id)
    {
        var entry = Settings.Profiles.FirstOrDefault(p => p.Id == id);
        if (entry == null)
            return;
        if (Settings.Profiles.Count <= 1)
            throw new ManagerException("At least one profile must remain.");

        Settings.Profiles.Remove(entry);
        if (Settings.SelectedProfileId == id)
            Settings.SelectedProfileId = Settings.Profiles[0].Id;
        Save();
        _log?.Invoke($"Profile '{entry.DisplayName}' removed from the Manager list. Its user data was kept at '{Path.Combine(_dataRoot, "Profiles", entry.Id)}'.");
    }

    public void SelectProfile(string id)
    {
        if (Settings.Profiles.All(p => p.Id != id))
            throw new ManagerException("The profile was not found.");
        if (Settings.SelectedProfileId == id)
            return;
        Settings.SelectedProfileId = id;
        Save();
    }

    public void SetBotExecutablePath(string path)
    {
        Settings.BotExecutablePath = string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path.Trim());
        Save();
    }

    public static bool IsValidDisplayName(string displayName)
    {
        var cleaned = CleanDisplayName(displayName);
        return !string.IsNullOrEmpty(cleaned);
    }

    public static string CleanDisplayName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        var chars = name.Where(c => !char.IsControl(c)).ToArray();
        var cleaned = new string(chars).Trim();
        if (cleaned.Length > 50)
            cleaned = cleaned.Substring(0, 50).Trim();
        return cleaned;
    }

    private string CreateUniqueId(string displayName, HashSet<string> usedIds)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in displayName)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }

        var baseId = sb.ToString().Trim('-', '.');
        if (baseId.Length == 0)
            baseId = "Profile";
        if (baseId.Length > 40)
            baseId = baseId.Substring(0, 40).TrimEnd('-', '.');
        if (baseId.Length == 0)
            baseId = "Profile";
        if (ReservedNames.Contains(baseId))
            baseId = "Profile-" + baseId;

        bool Exists(string candidate) =>
            usedIds.Contains(candidate) ||
            Directory.Exists(Path.Combine(_dataRoot, "Profiles", candidate)) ||
            File.Exists(Path.Combine(_dataRoot, "Profiles", candidate));

        var id = baseId;
        for (var i = 2; Exists(id); i++)
            id = baseId + "-" + i;

        return id;
    }

    private static bool IsReservedStem(string id)
    {
        var dot = id.IndexOf('.');
        var stem = dot >= 0 ? id.Substring(0, dot) : id;
        return ReservedNames.Contains(stem);
    }
}
