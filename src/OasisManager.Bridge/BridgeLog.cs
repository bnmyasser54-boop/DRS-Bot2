using System;
using System.IO;
using System.Text;
using OasisManager.Shared.Protocol;

namespace OasisManager.Bridge;

/// <summary>
/// Minimal append-only operational log for the Bridge. Never log tokens, credentials,
/// account names, character names or any other personal data.
/// </summary>
internal static class BridgeLog
{
    private static readonly object Gate = new();
    private static readonly string LogFilePath = ResolveLogPath();

    public static void Write(string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [pid {Environment.ProcessId}] {message}{Environment.NewLine}";
            lock (Gate)
            {
                if (!string.IsNullOrEmpty(LogFilePath))
                    File.AppendAllText(LogFilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break the bot.
        }
    }

    private static string ResolveLogPath()
    {
        try
        {
            var directory = Environment.GetEnvironmentVariable(ProtocolConstants.LogDirEnvVar);
            if (string.IsNullOrWhiteSpace(directory))
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                    return null;
                directory = Path.Combine(localAppData, "OasisManager", "logs");
            }

            Directory.CreateDirectory(directory);
            return Path.Combine(directory, "bridge.log");
        }
        catch
        {
            return null;
        }
    }
}
