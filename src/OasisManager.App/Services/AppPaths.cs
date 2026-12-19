using System;
using System.IO;

namespace OasisManager.App.Services;

/// <summary>
/// Central place for every Manager path. Nothing here is hardcoded to a personal folder.
/// The data root defaults to %LOCALAPPDATA%\OasisManager and can be overridden with
/// OASISMANAGER_DATA_DIR (used by tests).
/// </summary>
public static class AppPaths
{
    public const string DataDirEnvVar = "OASISMANAGER_DATA_DIR";

    public static string ResolveDataRoot()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return Path.GetFullPath(overrideDir.Trim());

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "OasisManager");
    }

    public static string DataRoot => ResolveDataRoot();

    public static string InstallDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string BundledBotDir => Path.Combine(InstallDir, "Bot");

    public static string BundledBridgeDir => Path.Combine(InstallDir, "Bot", "Data", "Plugins");

    public static string ProfilesDir => Path.Combine(DataRoot, "Profiles");

    public static string LogsDir => Path.Combine(DataRoot, "logs");

    public static string UpdatesDir => Path.Combine(DataRoot, "updates");

    public static string ManagerSettingsFile => Path.Combine(DataRoot, "manager-settings.json");

    public static string ManagerLogFile => Path.Combine(LogsDir, "manager.log");

    public static string BridgeLogFile => Path.Combine(LogsDir, "bridge.log");

    public static string CrashLogFile => Path.Combine(DataRoot, "manager-crash.log");

    public static string UpdateLogFile => Path.Combine(DataRoot, "update.log");

    public static string ProfileDir(string profileId) => Path.Combine(ProfilesDir, profileId);

    public static string ProfileUserDir(string profileId) => Path.Combine(ProfileDir(profileId), "User");

    public static string ProfileRuntimeDir(string profileId) => Path.Combine(ProfileDir(profileId), "Runtime");

    public static void EnsureDirectory(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            Directory.CreateDirectory(path);
    }
}
