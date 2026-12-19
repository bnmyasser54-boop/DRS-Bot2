using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using OasisManager.Shared.Protocol;

namespace OasisManager.App.Services;

public sealed class LaunchSpec
{
    public string BotSourceDir { get; init; } = "";
    public string ExePath { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string UserRoot { get; init; } = "";
    public bool IsExternal { get; init; }
}

/// <summary>
/// Prepares an isolated per-profile runtime sandbox for the stock OasisBot 2.10.1 portable:
///   Profiles\&lt;id&gt;\Runtime\  = hardlinks (or copies) of the bot root files
///                              + directory junctions to the bot's root folders
///                              + User junction to Profiles\&lt;id&gt;\User
/// OasisBot computes its user folder as &lt;BasePath&gt;\User, so launching Runtime\OasisBot.exe -p Default
/// makes it read/write only the profile's own User folder without modifying the bot itself.
/// </summary>
public static class BotRuntimePreparer
{
    private static readonly string[] BridgeFiles = { "OasisManager.Bridge.dll", "OasisManager.Shared.dll" };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    public static bool ValidateBotDirectory(string directory, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(directory))
        {
            error = "No OasisBot folder was selected.";
            return false;
        }

        string full;
        try { full = Path.GetFullPath(directory); }
        catch (Exception)
        {
            error = "The OasisBot folder path is not valid.";
            return false;
        }

        if (!Directory.Exists(full))
        {
            error = $"The OasisBot folder '{full}' was not found.";
            return false;
        }

        var exe = Path.Combine(full, "OasisBot.exe");
        if (!File.Exists(exe))
        {
            error = $"'{full}' does not contain OasisBot.exe. Select the OasisBot 2.10.1 Portable folder.";
            return false;
        }

        if (!File.Exists(Path.Combine(full, "RSBot.Core.dll")))
        {
            error = $"'{full}' does not contain RSBot.Core.dll. Select the complete OasisBot 2.10.1 Portable folder.";
            return false;
        }

        var version = ReadBotVersion(exe);
        if (!IsTargetVersion(version))
        {
            error = $"OasisBot {AppInfo.TargetBotVersion} is required, but '{full}' contains version '{version ?? "unknown"}'.";
            return false;
        }

        return true;
    }

    public static string ReadBotVersion(string exePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var raw = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion;
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var plus = raw.IndexOf('+');
            if (plus >= 0)
                raw = raw.Substring(0, plus);
            return raw.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTargetVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        var v = version.Trim().TrimStart('v', 'V');
        return v == AppInfo.TargetBotVersion || v.StartsWith(AppInfo.TargetBotVersion + ".", StringComparison.Ordinal);
    }

    public static bool TryResolveBotSource(string externalOverride, string installDir, out string sourceDir, out bool isExternal, out string error)
    {
        error = "";
        isExternal = false;
        sourceDir = "";

        if (!string.IsNullOrWhiteSpace(externalOverride))
        {
            if (ValidateBotDirectory(externalOverride, out var extError))
            {
                sourceDir = Path.GetFullPath(externalOverride.Trim());
                isExternal = true;
                return true;
            }

            error = "The configured external OasisBot folder is not usable: " + extError +
                    " Fix it or choose 'Use bundled Bot' in Settings.";
            return false;
        }

        var bundled = Path.Combine(installDir, "Bot");
        if (ValidateBotDirectory(bundled, out var bundledError))
        {
            sourceDir = Path.GetFullPath(bundled);
            return true;
        }

        error = "The bundled OasisBot 2.10.1 folder is missing or incomplete (" + bundledError +
                "). Reinstall the package or select a compatible OasisBot 2.10.1 folder in Settings.";
        return false;
    }

    public static LaunchSpec PrepareLaunch(string profileId, string profileDisplayName, string externalOverride, string dataRoot, string installDir, Action<string> log = null)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || profileId.Contains(".."))
            throw new ManagerException("The profile folder name is not valid.");

        if (!TryResolveBotSource(externalOverride, installDir, out var botSource, out var isExternal, out var sourceError))
            throw new ManagerException(sourceError);

        EnsureBridgePlugins(botSource, installDir, log);

        var userRoot = Path.Combine(dataRoot, "Profiles", profileId, "User");
        var runtime = Path.Combine(dataRoot, "Profiles", profileId, "Runtime");
        Directory.CreateDirectory(userRoot);
        PrepareRuntime(runtime, userRoot, botSource, log);

        log?.Invoke($"Prepared isolated runtime for profile '{profileDisplayName}' using bot source '{botSource}' ({(isExternal ? "external folder" : "bundled Bot")}).");
        return new LaunchSpec
        {
            BotSourceDir = botSource,
            ExePath = Path.Combine(runtime, "OasisBot.exe"),
            WorkingDirectory = runtime,
            UserRoot = userRoot,
            IsExternal = isExternal,
        };
    }

    private static void EnsureBridgePlugins(string botSourceDir, string installDir, Action<string> log)
    {
        var sourcePlugins = Path.Combine(installDir, "Bot", "Data", "Plugins");
        var targetPlugins = Path.Combine(botSourceDir, "Data", "Plugins");

        if (string.Equals(Path.GetFullPath(sourcePlugins), Path.GetFullPath(targetPlugins), StringComparison.OrdinalIgnoreCase))
        {
            foreach (var file in BridgeFiles)
            {
                if (!File.Exists(Path.Combine(targetPlugins, file)))
                    throw new ManagerException($"The Bridge plugin file '{file}' is missing from the installation (Bot\\Data\\Plugins). Reinstall the package.");
            }
            return;
        }

        try
        {
            Directory.CreateDirectory(targetPlugins);
        }
        catch (Exception ex)
        {
            throw new ManagerException($"Could not prepare the external OasisBot folder '{botSourceDir}': {ex.Message}", ex);
        }

        foreach (var file in BridgeFiles)
        {
            var source = Path.Combine(sourcePlugins, file);
            if (!File.Exists(source))
                throw new ManagerException($"The Bridge plugin file '{file}' is missing from the installation (Bot\\Data\\Plugins). Reinstall the package.");

            var target = Path.Combine(targetPlugins, file);
            try
            {
                if (File.Exists(target) && SameContent(source, target))
                    continue;
                var temp = target + ".oasismanager-" + Guid.NewGuid().ToString("N") + ".tmp";
                File.Copy(source, temp, true);
                File.Move(temp, target, true);
                log?.Invoke($"Installed Bridge plugin file '{file}' into external OasisBot folder '{botSourceDir}'.");
            }
            catch (Exception ex)
            {
                throw new ManagerException($"Could not copy '{file}' into '{targetPlugins}'. Close OasisBot or choose another folder. Details: {ex.Message}", ex);
            }
        }
    }

    private static bool SameContent(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (fa.Length != fb.Length)
                return false;
            using var sa = File.OpenRead(a);
            using var sb = File.OpenRead(b);
            var sha = System.Security.Cryptography.SHA256.HashData(sa);
            var shb = System.Security.Cryptography.SHA256.HashData(sb);
            return sha.AsSpan().SequenceEqual(shb);
        }
        catch
        {
            return false;
        }
    }

    private static void PrepareRuntime(string runtimeDir, string userRoot, string botSource, Action<string> log)
    {
        try
        {
            if (Directory.Exists(runtimeDir))
            {
                foreach (var file in Directory.GetFiles(runtimeDir))
                    File.Delete(file);

                foreach (var dir in Directory.GetDirectories(runtimeDir))
                {
                    var attributes = File.GetAttributes(dir);
                    if ((attributes & FileAttributes.ReparsePoint) == 0)
                        throw new ManagerException($"Unexpected real folder '{dir}' was found inside the runtime sandbox. Move it out of the way and try again.");
                    // Deleting a junction removes only the link, never the target data.
                    Directory.Delete(dir, false);
                }
            }
            else
            {
                Directory.CreateDirectory(runtimeDir);
            }
        }
        catch (ManagerException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ManagerException($"The runtime sandbox '{runtimeDir}' could not be prepared: {ex.Message}. Close any running OasisBot for this profile and try again.", ex);
        }

        // Root files: hardlink when on the same volume, otherwise copy. Hardlinks never change the source unless written in place.
        foreach (var sourceFile in Directory.GetFiles(botSource))
        {
            var name = Path.GetFileName(sourceFile);
            var targetFile = Path.Combine(runtimeDir, name);
            if (!CreateHardLinkW(targetFile, sourceFile, IntPtr.Zero))
                File.Copy(sourceFile, targetFile, true);
        }

        // Root folders become junctions so shared read-only bot data is not duplicated per profile.
        foreach (var sourceDir in Directory.GetDirectories(botSource))
        {
            var name = Path.GetFileName(sourceDir);
            if (string.Equals(name, "User", StringComparison.OrdinalIgnoreCase))
                continue;
            CreateJunction(Path.Combine(runtimeDir, name), sourceDir);
        }

        // The only writable bot folder is the per-profile User folder.
        CreateJunction(Path.Combine(runtimeDir, "User"), userRoot);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        if (!Directory.Exists(targetPath))
            Directory.CreateDirectory(targetPath);

        var link = Path.GetFullPath(linkPath);
        var target = Path.GetFullPath(targetPath);
        if (link.Contains('"') || target.Contains('"'))
            throw new ManagerException("The profile or bot path contains characters that cannot be used for a folder junction.");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi) ?? throw new ManagerException("Could not start cmd.exe to create a folder junction.");
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(); } catch { /* ignore */ }
                throw new ManagerException($"Timed out creating the folder junction '{link}' -> '{target}'.");
            }
            if (process.ExitCode != 0 || !Directory.Exists(link))
                throw new ManagerException($"Could not create the folder junction '{link}' -> '{target}' (exit code {process.ExitCode}). Profile isolation requires an NTFS drive.");
        }
        catch (ManagerException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ManagerException($"Could not create the folder junction '{link}' -> '{target}': {ex.Message}", ex);
        }
    }
}
