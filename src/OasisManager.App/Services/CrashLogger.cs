using System;
using System.IO;
using System.Text;

namespace OasisManager.App.Services;

/// <summary>Writes crash details to %LOCALAPPDATA%\OasisManager\manager-crash.log.</summary>
public static class CrashLogger
{
    private static readonly object Gate = new();

    public static void WriteCrash(string source, Exception exception)
    {
        try
        {
            var path = AppPaths.CrashLogFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? AppPaths.DataRoot);
            var sb = new StringBuilder();
            sb.AppendLine("============================================================");
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}");
            sb.AppendLine($"Manager: {AppInfo.VersionLabel}  OS: {Environment.OSVersion}  Process: {(Environment.Is64BitProcess ? "x64" : "x86")}");
            sb.AppendLine(exception?.ToString() ?? "(no exception object)");
            if (exception?.InnerException != null)
                sb.AppendLine("Inner: " + exception.InnerException);
            lock (Gate)
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Crash logging must never throw.
        }
    }
}
