using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace OasisManager.Shared.Updates;

public static class UpdateConstants
{
    public const string RepositoryOwner = "bnmyasser54-boop";
    public const string RepositoryName = "DRS-Bot2";
    public const string ReleaseTag = "latest-update";
    public const string ManifestAssetName = "update-manifest.json";
    public const string AutoUpdateAssetName = "OasisManager-AutoUpdate.zip";
    public const string LiteAssetName = "OasisManager-Lite.zip";

    public const string ManifestUrl =
        "https://github.com/" + RepositoryOwner + "/" + RepositoryName + "/releases/download/" + ReleaseTag + "/" + ManifestAssetName;

    public const string LatestReleaseApiUrl =
        "https://api.github.com/repos/" + RepositoryOwner + "/" + RepositoryName + "/releases/tags/" + ReleaseTag;
}

public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; }

    [JsonPropertyName("commit")]
    public string Commit { get; set; }

    [JsonPropertyName("channel")]
    public string Channel { get; set; }

    [JsonPropertyName("builtAtUtc")]
    public string BuiltAtUtc { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = new();

    [JsonPropertyName("notes")]
    public string Notes { get; set; }
}

public sealed class UpdatePlan
{
    public string ManagerExePath { get; set; }
    public int ManagerProcessId { get; set; }
    public string ZipPath { get; set; }
    public string ExpectedSha256 { get; set; }
    public long ExpectedSize { get; set; }
    public string BotExecutablePath { get; set; }
    public string Version { get; set; }
    public string Commit { get; set; }
}

public sealed class UpdateApplyResult
{
    public bool Success { get; set; }
    public string Message { get; set; }
    public List<string> FilesUpdated { get; set; } = new();
    public List<string> FilesBackedUp { get; set; } = new();
}

public sealed class UpdateException : Exception
{
    public string Code { get; }

    public UpdateException(string code, string message, Exception inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}
