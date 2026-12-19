using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using OasisManager.Shared.Updates;

namespace OasisManager.App.Services;

public enum UpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Installing,
    Error,
}

public sealed class UpdateStateInfo
{
    public UpdateStatus Status { get; init; } = UpdateStatus.Idle;
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public UpdateManifest Manifest { get; init; }
    public double ProgressPercent { get; init; }
    public string CurrentVersion { get; init; } = "";

    public bool IsBusy => Status == UpdateStatus.Checking || Status == UpdateStatus.Downloading || Status == UpdateStatus.Installing;
    public bool CanInstall => Status == UpdateStatus.Available && Manifest != null;
}

/// <summary>
/// Checks the stable latest-update GitHub release, downloads and verifies the incremental package
/// (size + SHA-256), writes an update plan and starts the stand-alone updater. The updater applies
/// the package only after this Manager process has exited and then restarts the Manager.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly string _dataRoot;
    private readonly string _updatesDir;
    private readonly string _installDir;
    private readonly Func<string> _botExecutablePathProvider;
    private readonly Action<Action> _ui;
    private readonly Action<string, string> _log;
    private readonly string _currentVersion;
    private readonly string _manifestUrl;
    private readonly string _updaterExePath;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();

    private UpdateStateInfo _current;
    private UpdateManifest _availableManifest;

    public event Action<UpdateStateInfo> StateChanged;

    public UpdateStateInfo Current
    {
        get { lock (_stateGate) return _current; }
    }

    public UpdateService(
        string dataRoot,
        string installDir,
        Func<string> botExecutablePathProvider,
        Action<Action> ui,
        Action<string, string> log,
        string currentVersion = null,
        string manifestUrl = null)
    {
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        _updatesDir = Path.Combine(_dataRoot, "updates");
        _installDir = installDir ?? throw new ArgumentNullException(nameof(installDir));
        _botExecutablePathProvider = botExecutablePathProvider ?? (() => "");
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _currentVersion = currentVersion ?? AppInfo.Version;
        _manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? UpdateConstants.ManifestUrl : manifestUrl;
        _updaterExePath = Path.Combine(_installDir, "OasisManager.Updater.exe");
        _current = new UpdateStateInfo
        {
            Status = UpdateStatus.Idle,
            Title = "Updates not checked yet",
            Detail = "The Manager checks for updates at startup and every 6 hours.",
            CurrentVersion = _currentVersion,
        };

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OasisManager", SanitizeVersion(_currentVersion)));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static string SanitizeVersion(string version)
    {
        var text = string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim();
        foreach (var c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))
                return "0.0.0";
        }
        return text;
    }

    public async Task<UpdateStateInfo> CheckAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = Current;
            if (existing.Status == UpdateStatus.Checking || existing.Status == UpdateStatus.Downloading || existing.Status == UpdateStatus.Installing)
                return existing;

            Set(new UpdateStateInfo
            {
                Status = UpdateStatus.Checking,
                Title = "Checking for updates...",
                Detail = "Contacting the latest-update release on GitHub.",
                CurrentVersion = _currentVersion,
            });

            try
            {
                var manifest = await UpdateManifestClient.FetchAsync(_http, _manifestUrl, cancellationToken).ConfigureAwait(false);
                if (VersionUtil.Compare(manifest.Version, _currentVersion) > 0)
                {
                    _availableManifest = manifest;
                    var info = new UpdateStateInfo
                    {
                        Status = UpdateStatus.Available,
                        Title = $"Update {manifest.Version} available",
                        Detail = $"Installed: {_currentVersion}. Click 'Install update and restart' to update and restart the Manager.",
                        Manifest = manifest,
                        CurrentVersion = _currentVersion,
                    };
                    _log("INFO", $"Update available: {manifest.Version} (installed {_currentVersion}); package {manifest.Size} bytes, SHA-256 {manifest.Sha256}.");
                    Set(info);
                    return info;
                }

                var upToDate = new UpdateStateInfo
                {
                    Status = UpdateStatus.UpToDate,
                    Title = "Up to date",
                    Detail = $"Version {_currentVersion} is the latest published build (latest: {manifest.Version}).",
                    Manifest = manifest,
                    CurrentVersion = _currentVersion,
                };
                _log("INFO", $"Update check: up to date ({_currentVersion}); published version {manifest.Version}.");
                Set(upToDate);
                return upToDate;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = Describe(ex);
                _log("WARN", "Update check failed: " + message);
                var error = new UpdateStateInfo
                {
                    Status = UpdateStatus.Error,
                    Title = "Update check failed",
                    Detail = message,
                    CurrentVersion = _currentVersion,
                };
                Set(error);
                return error;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Downloads and verifies the available package, writes the update plan and starts the updater.
    /// Returns true when the updater is running and the Manager should now exit.
    /// </summary>
    public async Task<bool> InstallAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifest = _availableManifest;
            if (Current.Status != UpdateStatus.Available || manifest == null)
            {
                SetError("No verified update is ready to install. Run 'Check for updates' first.");
                return false;
            }

            string tempPath = null;
            try
            {
                Directory.CreateDirectory(_updatesDir);
                var zipName = "OasisManager-AutoUpdate-" + SafeFileName(manifest.Version) + ".zip";
                var zipPath = Path.Combine(_updatesDir, zipName);
                tempPath = zipPath + ".download";
                TryDelete(tempPath);

                _log("INFO", $"Downloading update {manifest.Version} ({manifest.Size} bytes) from the latest-update release.");
                Set(new UpdateStateInfo
                {
                    Status = UpdateStatus.Downloading,
                    Title = $"Downloading update {manifest.Version}...",
                    Detail = "Starting download...",
                    Manifest = manifest,
                    ProgressPercent = 0,
                    CurrentVersion = _currentVersion,
                });

                await DownloadAsync(manifest, tempPath, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                HashVerifier.VerifyFile(tempPath, manifest.Sha256, manifest.Size);
                _log("INFO", $"Update package verified: size {manifest.Size} bytes, SHA-256 matches the manifest.");
                File.Move(tempPath, zipPath, true);
                tempPath = null;

                var plan = new UpdatePlan
                {
                    ManagerExePath = AppInfo.ManagerExePath,
                    ManagerProcessId = Environment.ProcessId,
                    ZipPath = zipPath,
                    ExpectedSha256 = manifest.Sha256,
                    ExpectedSize = manifest.Size,
                    BotExecutablePath = SafeBotExecutablePath(),
                    Version = manifest.Version,
                    Commit = manifest.Commit,
                };
                var planPath = Path.Combine(_updatesDir, "update-plan.json");
                File.WriteAllText(planPath, JsonSerializer.Serialize(plan, ProtocolJson.Options));

                // Run the updater from a private copy under the Manager data folder instead of from
                // the installation folder. A process cannot overwrite the assemblies it has loaded
                // itself, and the updater needs to replace OasisManager.Shared.dll and its own
                // OasisManager.Updater.* files in the installation folder.
                var runnerDir = Path.Combine(_updatesDir, "runner");
                PrepareUpdaterRunner(runnerDir);
                var runnerExe = Path.Combine(runnerDir, "OasisManager.Updater.exe");

                var psi = new ProcessStartInfo
                {
                    FileName = runnerExe,
                    Arguments = $"--plan \"{planPath}\"",
                    WorkingDirectory = runnerDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                var updater = Process.Start(psi);
                if (updater == null)
                    throw new UpdateException(ErrorCodes.UpdateFailed, "The updater process could not be started.");

                _log("INFO", $"Updater started (PID {updater.Id}); waiting for the Manager to exit before applying version {manifest.Version}.");
                Set(new UpdateStateInfo
                {
                    Status = UpdateStatus.Installing,
                    Title = $"Installing update {manifest.Version}...",
                    Detail = "The Manager will close, apply the verified files and restart automatically.",
                    Manifest = manifest,
                    ProgressPercent = 100,
                    CurrentVersion = _currentVersion,
                });
                return true;
            }
            catch (OperationCanceledException)
            {
                TryDelete(tempPath);
                SetError("The update was cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                TryDelete(tempPath);
                var message = Describe(ex);
                _log("ERROR", "Update failed before installation: " + message);
                SetError(message);
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void PrepareUpdaterRunner(string runnerDir)
    {
        if (!File.Exists(_updaterExePath))
            throw new UpdateException(ErrorCodes.UpdateFailed, "OasisManager.Updater.exe was not found in the installation folder. Reinstall the Lite package.");

        // A previous updater process has already exited by the time a new update is installed.
        try { if (Directory.Exists(runnerDir)) Directory.Delete(runnerDir, true); } catch { /* best effort */ }
        Directory.CreateDirectory(runnerDir);

        var files = new[]
        {
            "OasisManager.Updater.exe",
            "OasisManager.Updater.dll",
            "OasisManager.Updater.deps.json",
            "OasisManager.Updater.runtimeconfig.json",
            "OasisManager.Shared.dll",
        };
        foreach (var name in files)
        {
            var source = Path.Combine(_installDir, name);
            if (!File.Exists(source))
                throw new UpdateException(ErrorCodes.UpdateFailed, $"The updater file '{name}' was not found in the installation folder. Reinstall the Lite package.");
            File.Copy(source, Path.Combine(runnerDir, name), true);
        }
    }

    private async Task DownloadAsync(UpdateManifest manifest, string tempPath, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, manifest.Url);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException(ErrorCodes.UpdateFailed, $"The update download failed (HTTP {(int)response.StatusCode}). Please try again later.");

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > UpdateApplier.MaxPackageBytes)
            throw new UpdateException(ErrorCodes.InvalidPackage, "The update package reported by the server is too large.");

        long total = 0;
        var lastReported = 0.0;
        var lastReportTicks = Environment.TickCount64;

        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var destination = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > UpdateApplier.MaxPackageBytes || (manifest.Size > 0 && total > manifest.Size))
                    throw new UpdateException(ErrorCodes.InvalidPackage, "The downloaded update is larger than the size stated in the manifest.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                var percent = manifest.Size > 0 ? Math.Min(100.0, total * 100.0 / manifest.Size) : 0;
                var now = Environment.TickCount64;
                if (percent - lastReported >= 1.0 || now - lastReportTicks >= 350)
                {
                    lastReported = percent;
                    lastReportTicks = now;
                    var reported = percent;
                    var downloaded = total;
                    Set(new UpdateStateInfo
                    {
                        Status = UpdateStatus.Downloading,
                        Title = $"Downloading update {manifest.Version}... {reported:0}%",
                        Detail = $"{downloaded / 1048576.0:0.0} MB of {manifest.Size / 1048576.0:0.0} MB",
                        Manifest = manifest,
                        ProgressPercent = reported,
                        CurrentVersion = _currentVersion,
                    });
                }
            }
        }

        if (manifest.Size > 0 && total != manifest.Size)
            throw new UpdateException(ErrorCodes.HashMismatch, $"The downloaded update size ({total} bytes) does not match the manifest ({manifest.Size} bytes).");
    }

    private string SafeBotExecutablePath()
    {
        try { return _botExecutablePathProvider() ?? ""; }
        catch { return ""; }
    }

    private void SetError(string detail)
    {
        Set(new UpdateStateInfo
        {
            Status = UpdateStatus.Error,
            Title = "Update failed",
            Detail = detail,
            CurrentVersion = _currentVersion,
        });
    }

    private void Set(UpdateStateInfo state)
    {
        lock (_stateGate)
            _current = state;
        _ui(() => StateChanged?.Invoke(state));
    }

    private static string SafeFileName(string value)
    {
        var text = string.IsNullOrWhiteSpace(value) ? "update" : value.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            text = text.Replace(c, '_');
        return text;
    }

    private static string Describe(Exception ex)
    {
        switch (ex)
        {
            case UpdateException uex:
                return uex.Message;
            case HttpRequestException hex:
                return "Could not reach GitHub (" + hex.Message + "). Check the internet connection and try again.";
            case TaskCanceledException:
                return "The request timed out. Check the internet connection and try again.";
            case IOException ioex:
                return "A file error occurred: " + ioex.Message;
            default:
                return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
