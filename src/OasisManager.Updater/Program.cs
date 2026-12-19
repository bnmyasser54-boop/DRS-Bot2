using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using OasisManager.Shared.Updates;

namespace OasisManager.Updater;

/// <summary>
/// Stand-alone updater started by the Manager right before it exits. It waits for the Manager
/// process to end, verifies the downloaded package against the manifest SHA-256/size, applies the
/// whitelisted Manager/Bridge files through <see cref="UpdateApplier"/>, then starts the Manager
/// again. On any failure the existing Manager is restarted untouched and the error is logged.
/// </summary>
internal static class Program
{
    private const string PlanArgument = "--plan";
    private const int MaxLogBytes = 1024 * 1024;

    private static readonly object LogGate = new();
    private static string _logPath;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            _logPath = ResolveLogPath();
            var planPath = ParsePlanPath(args);
            if (planPath == null)
            {
                Log($"updater invoked without {PlanArgument} <plan.json>");
                return 2;
            }

            if (!File.Exists(planPath))
            {
                Log($"update plan was not found: {planPath}");
                return 2;
            }

            UpdatePlan plan;
            try
            {
                var json = await File.ReadAllTextAsync(planPath).ConfigureAwait(false);
                plan = JsonSerializer.Deserialize<UpdatePlan>(json, ProtocolJson.Options);
            }
            catch (Exception ex)
            {
                Log("update plan is not valid JSON: " + ex.Message);
                return 2;
            }

            if (plan == null || string.IsNullOrWhiteSpace(plan.ManagerExePath) || string.IsNullOrWhiteSpace(plan.ZipPath))
            {
                Log("update plan is incomplete");
                return 2;
            }

            Log($"updater started: version={plan.Version} commit={plan.Commit} managerPid={plan.ManagerProcessId}");

            var exited = await WaitForManagerExitAsync(plan).ConfigureAwait(false);
            if (!exited)
            {
                Log("the Manager did not exit in time; update aborted and nothing was changed");
                return 3;
            }

            // Give Windows a moment to release file handles held by the Manager.
            await Task.Delay(600).ConfigureAwait(false);

            UpdateApplyResult result = null;
            try
            {
                result = UpdateApplier.Apply(plan, Log);
                Log($"update applied successfully: {result.FilesUpdated.Count} file(s) updated");
            }
            catch (Exception ex)
            {
                Log("update failed: " + ex.Message);
            }

            TryDelete(planPath);
            TryDelete(plan.ZipPath);

            var managerExe = File.Exists(plan.ManagerExePath)
                ? plan.ManagerExePath
                : ResolveFallbackManagerPath(planPath, plan.ManagerExePath);

            if (managerExe == null)
            {
                Log("could not find the Manager executable to restart");
                return 4;
            }

            if (result?.Success == true)
            {
                Log("restarting the Manager with the updated files");
            }
            else
            {
                Log("restarting the existing Manager because the update did not complete");
            }

            if (StartManager(managerExe, Log))
                return result?.Success == true ? 0 : 1;

            return 4;
        }
        catch (Exception ex)
        {
            Log("updater fatal error: " + ex);
            return 5;
        }
    }

    private static string ParsePlanPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], PlanArgument, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(PlanArgument + "=", StringComparison.OrdinalIgnoreCase))
                return args[i].Substring(PlanArgument.Length + 1);
        }

        return null;
    }

    private static async Task<bool> WaitForManagerExitAsync(UpdatePlan plan)
    {
        if (plan.ManagerProcessId <= 0)
            return true;

        Process process;
        try
        {
            process = Process.GetProcessById(plan.ManagerProcessId);
        }
        catch (ArgumentException)
        {
            return true; // already exited
        }
        catch (InvalidOperationException)
        {
            return true;
        }

        using (process)
        {
            try
            {
                var expectedName = Path.GetFileNameWithoutExtension(plan.ManagerExePath);
                if (!string.IsNullOrEmpty(expectedName) &&
                    !string.Equals(process.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    // PID was reused by an unrelated process.
                    return true;
                }
            }
            catch
            {
                return true;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            catch (Exception ex)
            {
                Log("error while waiting for the Manager to exit: " + ex.Message);
                return false;
            }
        }
    }

    private static string ResolveFallbackManagerPath(string planPath, string managerExePath)
    {
        // The manager exe should always exist even after a rollback; as a last resort look for
        // OasisManager.App.exe next to the plan's parent directory tree is not safe, so only
        // reuse the configured path.
        var full = Path.GetFullPath(managerExePath);
        if (File.Exists(full))
            return full;

        Log("expected Manager executable is missing after update: " + managerExePath);
        return null;
    }

    private static bool StartManager(string managerExePath, Action<string> log)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = managerExePath,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(managerExePath)) ?? string.Empty,
                UseShellExecute = true,
            };
            Process.Start(info);
            return true;
        }
        catch (Exception ex)
        {
            log("failed to start the Manager: " + ex.Message);
            return false;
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
            // best-effort cleanup
        }
    }

    private static string ResolveDataDir()
    {
        var overrideDir = Environment.GetEnvironmentVariable("OASISMANAGER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "OasisManager");
    }

    private static string ResolveLogPath()
    {
        try
        {
            var dir = ResolveDataDir();
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "update.log");
        }
        catch
        {
            return null;
        }
    }

    private static void Log(string message)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
            lock (LogGate)
            {
                if (!string.IsNullOrEmpty(_logPath))
                {
                    var info = new FileInfo(_logPath);
                    if (info.Exists && info.Length > MaxLogBytes)
                        File.Move(_logPath, _logPath + ".old", true);
                    File.AppendAllText(_logPath, line, Encoding.UTF8);
                }
            }
        }
        catch
        {
            // Logging must never crash the updater.
        }
    }
}
