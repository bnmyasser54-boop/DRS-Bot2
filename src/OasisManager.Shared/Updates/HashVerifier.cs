using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using OasisManager.Shared.Protocol;

namespace OasisManager.Shared.Updates;

public static class HashVerifier
{
    private static readonly Regex Sha256Pattern = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    public static bool IsSha256Hex(string value) =>
        !string.IsNullOrWhiteSpace(value) && Sha256Pattern.IsMatch(value.Trim());

    public static string ComputeSha256(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ComputeSha256(stream);
    }

    public static string ComputeSha256(Stream stream)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Verifies a file's SHA-256 and (optionally) exact byte size.</summary>
    public static void VerifyFile(string filePath, string expectedSha256, long expectedSize = 0)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new UpdateException(ErrorCodes.UpdateFailed, "Update package was not found.");

        if (!IsSha256Hex(expectedSha256))
            throw new UpdateException(ErrorCodes.HashMismatch, "Expected SHA-256 is missing or malformed.");

        var info = new FileInfo(filePath);
        if (expectedSize > 0 && info.Length != expectedSize)
            throw new UpdateException(
                ErrorCodes.HashMismatch,
                $"Update package size mismatch: expected {expectedSize} bytes, got {info.Length} bytes.");

        var actual = ComputeSha256(filePath);
        if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new UpdateException(
                ErrorCodes.HashMismatch,
                "Update package SHA-256 does not match the manifest.");
    }
}
