using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;

namespace OasisManager.Shared.Updates;

public static class UpdateManifestValidator
{
    public static void Validate(UpdateManifest manifest)
    {
        if (manifest == null)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest is missing.");

        if (string.IsNullOrWhiteSpace(manifest.Version))
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest has no version.");

        if (string.IsNullOrWhiteSpace(manifest.Commit) || manifest.Commit.Length > 64)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest has an invalid commit.");

        if (!HashVerifier.IsSha256Hex(manifest.Sha256))
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest has an invalid SHA-256.");

        if (manifest.Size <= 0 || manifest.Size > UpdateApplier.MaxPackageBytes)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest has an invalid size.");

        if (!Uri.TryCreate(manifest.Url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith(
                $"/{UpdateConstants.RepositoryOwner}/{UpdateConstants.RepositoryName}/releases/download/",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest download URL is not an official GitHub release URL.");
        }
    }
}

public static class UpdateManifestClient
{
    public static async Task<UpdateManifest> FetchAsync(
        HttpClient httpClient,
        string manifestUrl,
        CancellationToken cancellationToken = default)
    {
        if (httpClient == null)
            throw new ArgumentNullException(nameof(httpClient));

        using var response = await httpClient.GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException(ErrorCodes.UpdateFailed, $"Update manifest request failed ({(int)response.StatusCode}).");

        if (response.Content.Headers.ContentLength is > 64 * 1024)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest is unexpectedly large.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync().ConfigureAwait(false);
        if (json.Length > 64 * 1024)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest is unexpectedly large.");

        UpdateManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(json, ProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update manifest is not valid JSON.", ex);
        }

        UpdateManifestValidator.Validate(manifest);
        return manifest;
    }
}

/// <summary>
/// Applies a verified update package after the Manager has exited. Only whitelisted Manager files
/// and the Bridge plugin are written; bot user data is never touched. Any failure rolls back.
/// </summary>
public static class UpdateApplier
{
    public const long MaxPackageBytes = 300L * 1024 * 1024;
    private const long MaxExtractedBytes = 600L * 1024 * 1024;
    private const int MaxEntries = 1500;

    private static readonly string[] AllowedRootPrefixes =
    {
        "OasisManager.", "Wpf.Ui.", "CommunityToolkit.", "Microsoft.", "System.",
    };

    private static readonly string[] AllowedRootNames =
    {
        "build-info.json", "README.md", "QUICKSTART-ar.md", "CHANGED-FILES.txt",
    };

    private static readonly string[] AllowedRootExtensions = { ".exe", ".dll", ".json", ".md" };

    private static readonly string[] AllowedBridgeFiles =
    {
        "OasisManager.Bridge.dll", "OasisManager.Shared.dll",
    };

    private const string BridgePrefix = "Bot/Data/Plugins/";

    public static UpdateApplyResult Apply(UpdatePlan plan, Action<string> log = null)
    {
        if (plan == null)
            throw new ArgumentNullException(nameof(plan));

        void Log(string message) => log?.Invoke(message);

        if (string.IsNullOrWhiteSpace(plan.ManagerExePath))
            throw new UpdateException(ErrorCodes.UpdateFailed, "Manager executable path is missing in the update plan.");

        var managerExeFull = Path.GetFullPath(plan.ManagerExePath);
        var installDir = Path.GetDirectoryName(managerExeFull);
        if (string.IsNullOrEmpty(installDir) || !Directory.Exists(installDir))
            throw new UpdateException(ErrorCodes.UpdateFailed, "Manager install directory was not found.");

        if (!File.Exists(managerExeFull))
            throw new UpdateException(ErrorCodes.UpdateFailed, "Manager executable was not found.");

        if (string.IsNullOrWhiteSpace(plan.ZipPath) || !File.Exists(plan.ZipPath))
            throw new UpdateException(ErrorCodes.UpdateFailed, "Update package was not found.");

        HashVerifier.VerifyFile(plan.ZipPath, plan.ExpectedSha256, plan.ExpectedSize);
        Log("update package size and SHA-256 verified");

        var pendingDir = Path.GetDirectoryName(Path.GetFullPath(plan.ZipPath)) ?? Path.GetTempPath();
        var workDir = Path.Combine(pendingDir, ".apply-" + Guid.NewGuid().ToString("N"));
        var stageDir = Path.Combine(workDir, "stage");
        var backupDir = Path.Combine(workDir, "backup");
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(backupDir);

        var changedTargets = new List<(string Target, string Backup)>();
        var result = new UpdateApplyResult { Success = false };
        try
        {
            var staged = ExtractPackage(plan.ZipPath, stageDir, log);
            if (staged.Count == 0)
                throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains no supported files.");

            var botPluginDirs = ResolveBotPluginDirectories(installDir, plan.BotExecutablePath);
            Log("target bot plugin directories: " + (botPluginDirs.Count == 0 ? "(none)" : string.Join("; ", botPluginDirs)));

            var index = 0;
            foreach (var entry in staged)
            {
                string stagedFile = Path.Combine(stageDir, entry);
                if (!File.Exists(stagedFile))
                    continue;

                var targets = new List<string>();
                if (IsBridgeEntry(entry))
                {
                    var fileName = entry.Substring(BridgePrefix.Length);
                    foreach (var dir in botPluginDirs)
                        targets.Add(Path.Combine(dir, fileName));
                }
                else
                {
                    targets.Add(Path.Combine(installDir, entry));
                }

                if (targets.Count == 0)
                {
                    Log($"skipped {entry}: no target directory found");
                    continue;
                }

                foreach (var target in targets)
                {
                    var targetFull = Path.GetFullPath(target);
                    var targetDir = Path.GetDirectoryName(targetFull);
                    if (targetDir == null)
                        throw new UpdateException(ErrorCodes.InvalidPackage, "Refusing to write outside a valid directory.");
                    Directory.CreateDirectory(targetDir);

                    string backupPath = null;
                    if (File.Exists(targetFull))
                    {
                        var backupKey = (++index).ToString("D4") + "_" + Path.GetFileName(targetFull);
                        backupPath = Path.Combine(backupDir, backupKey);
                        File.Copy(targetFull, backupPath, true);
                        result.FilesBackedUp.Add(targetFull);
                    }

                    changedTargets.Add((targetFull, backupPath));

                    var temporary = targetFull + ".oasisupdate-" + Guid.NewGuid().ToString("N") + ".tmp";
                    File.Copy(stagedFile, temporary, true);
                    File.Move(temporary, targetFull, true);
                    result.FilesUpdated.Add(targetFull);
                    Log($"updated {targetFull}");
                }
            }

            if (result.FilesUpdated.Count == 0)
                throw new UpdateException(ErrorCodes.InvalidPackage, "Update package did not contain any applicable files.");

            result.Success = true;
            result.Message = $"Applied {result.FilesUpdated.Count} file(s).";
            return result;
        }
        catch (Exception ex)
        {
            Log("update failed: " + ex.Message);
            Rollback(changedTargets, log);
            if (ex is UpdateException)
                throw;
            throw new UpdateException(ErrorCodes.UpdateFailed, "Update failed: " + ex.Message, ex);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, true);
            }
            catch
            {
                // Cleanup is best-effort.
            }
        }
    }

    private static void Rollback(List<(string Target, string Backup)> changedTargets, Action<string> log)
    {
        for (var i = changedTargets.Count - 1; i >= 0; i--)
        {
            var (target, backup) = changedTargets[i];
            try
            {
                if (backup != null && File.Exists(backup))
                {
                    File.Copy(backup, target, true);
                    log?.Invoke($"rolled back {target}");
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                    log?.Invoke($"removed partial file {target}");
                }
            }
            catch
            {
                // Keep trying to roll back the remaining files.
            }
        }
    }

    private static List<string> ResolveBotPluginDirectories(string installDir, string botExecutablePath)
    {
        var dirs = new List<string>();
        void Add(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var full = Path.GetFullPath(Path.Combine(dir, "Data", "Plugins"));
            if (!dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                dirs.Add(full);
        }

        if (Directory.Exists(Path.Combine(installDir, "Bot")))
            Add(Path.Combine(installDir, "Bot"));

        if (!string.IsNullOrWhiteSpace(botExecutablePath))
        {
            var botDir = Path.GetDirectoryName(Path.GetFullPath(botExecutablePath));
            if (!string.IsNullOrWhiteSpace(botDir) && File.Exists(Path.Combine(botDir, "OasisBot.exe")))
                Add(botDir);
        }

        return dirs;
    }

    private static List<string> ExtractPackage(string zipPath, string stageDir, Action<string> log)
    {
        var staged = new List<string>();
        var zipInfo = new FileInfo(zipPath);
        if (zipInfo.Length > MaxPackageBytes)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update package is too large.");

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxEntries)
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains too many entries.");

        long total = 0;
        var stageRoot = Path.GetFullPath(stageDir);
        if (!stageRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            stageRoot += Path.DirectorySeparatorChar;

        foreach (var zipEntry in archive.Entries)
        {
            if (zipEntry.FullName.EndsWith("/", StringComparison.Ordinal))
                continue;

            var normalized = NormalizeEntryPath(zipEntry.FullName);
            if (!IsAllowedEntry(normalized))
            {
                log?.Invoke($"ignored unsupported entry in update package: {zipEntry.FullName}");
                continue;
            }

            total += zipEntry.Length;
            if (total > MaxExtractedBytes)
                throw new UpdateException(ErrorCodes.InvalidPackage, "Update package extracts to an unreasonable size.");

            var destination = Path.GetFullPath(Path.Combine(stageRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains an unsafe path.");

            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            zipEntry.ExtractToFile(destination, true);
            staged.Add(normalized);
        }

        return staged;
    }

    public static string NormalizeEntryPath(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains an empty entry path.");

        var normalized = entryPath.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.Contains(":", StringComparison.Ordinal) ||
            normalized.Contains('\0'))
        {
            throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains an unsafe path.");
        }

        var parts = normalized.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part == "." || part == "..")
                throw new UpdateException(ErrorCodes.InvalidPackage, "Update package contains an unsafe path.");
        }

        return string.Join("/", parts);
    }

    public static bool IsAllowedEntry(string normalizedPath)
    {
        if (IsBridgeEntry(normalizedPath))
            return true;

        if (normalizedPath.Contains('/', StringComparison.Ordinal))
            return false;

        if (AllowedRootNames.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
            return true;

        var ext = Path.GetExtension(normalizedPath);
        if (!AllowedRootExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return false;

        return AllowedRootPrefixes.Any(prefix => normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsBridgeEntry(string normalizedPath)
    {
        if (!normalizedPath.StartsWith(BridgePrefix, StringComparison.Ordinal))
            return false;
        var fileName = normalizedPath.Substring(BridgePrefix.Length);
        return AllowedBridgeFiles.Contains(fileName, StringComparer.Ordinal);
    }
}
