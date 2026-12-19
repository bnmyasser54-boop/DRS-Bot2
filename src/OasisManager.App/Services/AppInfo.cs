using System;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace OasisManager.App.Services;

/// <summary>
/// Product version stamped into the package as build-info.json by the packaging scripts.
/// Falls back to the assembly version for local development builds.
/// </summary>
public static class AppInfo
{
    public const string AppName = "OasisManager";
    public const string TargetBotVersion = "2.10.1";
    public const string RepositoryUrl = "https://github.com/bnmyasser54-boop/DRS-Bot2";

    private static readonly Lazy<BuildInfo> Info = new(Load, true);

    public static string Version => Info.Value.Version;
    public static string Commit => Info.Value.Commit;
    public static string BuiltAtUtc => Info.Value.BuiltAtUtc;

    public static string ShortCommit => string.IsNullOrEmpty(Commit) ? "unknown" : Commit.Substring(0, Math.Min(7, Commit.Length));

    public static string VersionLabel => "v" + Version + (ShortCommit == "local" ? " (dev)" : " (" + ShortCommit + ")");

    public static string ManagerExePath
    {
        get
        {
            var candidate = Path.Combine(AppPaths.InstallDir, "OasisManager.App.exe");
            if (File.Exists(candidate))
                return candidate;
            return Environment.ProcessPath ?? candidate;
        }
    }

    private static BuildInfo Load()
    {
        var fallbackVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var fallback = new BuildInfo { Version = fallbackVersion, Commit = "local", BuiltAtUtc = "" };
        try
        {
            var path = Path.Combine(AppPaths.InstallDir, "build-info.json");
            if (!File.Exists(path))
                return fallback;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string Get(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

            var version = Get("version");
            if (string.IsNullOrWhiteSpace(version))
                return fallback;

            return new BuildInfo
            {
                Version = version.Trim().TrimStart('v', 'V'),
                Commit = string.IsNullOrWhiteSpace(Get("commit")) ? "unknown" : Get("commit").Trim(),
                BuiltAtUtc = Get("builtAtUtc"),
            };
        }
        catch
        {
            return fallback;
        }
    }

    private sealed class BuildInfo
    {
        public string Version { get; init; } = "0.0.0";
        public string Commit { get; init; } = "local";
        public string BuiltAtUtc { get; init; } = "";
    }
}

public static class VersionUtil
{
    /// <summary>Compares two dotted version strings. Returns &gt;0 when a is newer than b.</summary>
    public static int Compare(string a, string b)
    {
        if (TryParse(a, out var va) && TryParse(b, out var vb))
            return va.CompareTo(vb);

        return string.CompareOrdinal(Normalize(a), Normalize(b));
    }

    private static string Normalize(string value) => (value ?? "").Trim().TrimStart('v', 'V');

    private static bool TryParse(string value, out Version version)
    {
        version = null;
        var text = Normalize(value);
        if (text.Length == 0)
            return false;
        var dash = text.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0)
            text = text.Substring(0, dash);
        return Version.TryParse(text, out version);
    }
}
