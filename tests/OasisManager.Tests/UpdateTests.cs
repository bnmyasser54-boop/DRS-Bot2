using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using OasisManager.Shared.Protocol;
using OasisManager.Shared.Updates;
using Xunit;

namespace OasisManager.Tests;

public class UpdateTests
{
    [Fact]
    public void HashVerifier_computes_known_sha256_and_accepts_it()
    {
        // SHA-256("abc")
        const string expected = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("abc"));
        Assert.Equal(expected, HashVerifier.ComputeSha256(stream));
        Assert.True(HashVerifier.IsSha256Hex(expected));
        Assert.True(HashVerifier.IsSha256Hex(expected.ToUpperInvariant()));
        Assert.False(HashVerifier.IsSha256Hex("abc"));
        Assert.False(HashVerifier.IsSha256Hex(expected + "0"));
        Assert.False(HashVerifier.IsSha256Hex(null));

        var dir = Path.Combine(Path.GetTempPath(), "OasisManagerTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "abc.bin");
            File.WriteAllText(file, "abc");
            HashVerifier.VerifyFile(file, expected, 3);
            var ex = Assert.Throws<UpdateException>(() => HashVerifier.VerifyFile(file, new string('0', 64), 3));
            Assert.Equal(ErrorCodes.HashMismatch, ex.Code);
            var sizeEx = Assert.Throws<UpdateException>(() => HashVerifier.VerifyFile(file, expected, 4));
            Assert.Equal(ErrorCodes.HashMismatch, sizeEx.Code);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static UpdateManifest ValidManifest() => new()
    {
        Version = "1.0.0",
        Commit = "0123456789abcdef",
        Channel = "latest-update",
        Sha256 = new string('a', 64),
        Size = 1234,
        Url = "https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip",
        Files = new() { "OasisManager.App.exe" },
    };

    [Fact]
    public void Manifest_validator_accepts_official_release_url()
    {
        UpdateManifestValidator.Validate(ValidManifest());
    }

    [Theory]
    [InlineData("http://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip")]
    [InlineData("https://evil.example.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/x.zip")]
    [InlineData("https://github.com/other/repo/releases/download/latest-update/x.zip")]
    [InlineData("https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/../../x.zip")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    public void Manifest_validator_rejects_non_official_or_non_https_urls(string url)
    {
        var manifest = ValidManifest();
        manifest.Url = url;
        var ex = Assert.Throws<UpdateException>(() => UpdateManifestValidator.Validate(manifest));
        Assert.Equal(ErrorCodes.InvalidPackage, ex.Code);
    }

    [Fact]
    public void Manifest_validator_rejects_bad_hash_size_and_missing_fields()
    {
        var badHash = ValidManifest();
        badHash.Sha256 = "xyz";
        Assert.Throws<UpdateException>(() => UpdateManifestValidator.Validate(badHash));

        var zeroSize = ValidManifest();
        zeroSize.Size = 0;
        Assert.Throws<UpdateException>(() => UpdateManifestValidator.Validate(zeroSize));

        var noVersion = ValidManifest();
        noVersion.Version = "";
        Assert.Throws<UpdateException>(() => UpdateManifestValidator.Validate(noVersion));

        Assert.Throws<UpdateException>(() => UpdateManifestValidator.Validate(null));
    }

    private static string CreatePackage(string dir, params (string Name, string Content)[] files)
    {
        var zipPath = Path.Combine(dir, "OasisManager-AutoUpdate.zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var stream = entry.Open();
            var bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
        return zipPath;
    }

    [Fact]
    public void UpdateApplier_updates_manager_and_bridge_but_never_touches_user_data()
    {
        var root = Path.Combine(Path.GetTempPath(), "OasisManagerApply-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "OasisManager");
        var botDir = Path.Combine(install, "Bot");
        var userProfile = Path.Combine(botDir, "User");
        var plugins = Path.Combine(botDir, "Data", "Plugins");
        var pending = Path.Combine(root, "pending");
        Directory.CreateDirectory(userProfile);
        Directory.CreateDirectory(plugins);
        Directory.CreateDirectory(pending);

        try
        {
            File.WriteAllText(Path.Combine(install, "OasisManager.App.exe"), "old-app");
            File.WriteAllText(Path.Combine(install, "build-info.json"), "old-info");
            File.WriteAllText(Path.Combine(install, "OasisManager.Updater.exe"), "old-updater");
            File.WriteAllText(Path.Combine(botDir, "OasisBot.exe"), "bot");
            File.WriteAllText(Path.Combine(plugins, "OasisManager.Bridge.dll"), "old-bridge");
            File.WriteAllText(Path.Combine(plugins, "OasisManager.Shared.dll"), "old-shared");
            File.WriteAllText(Path.Combine(userProfile, "Settings.rs"), "user-secret-must-stay");

            var zipPath = CreatePackage(
                pending,
                ("OasisManager.App.exe", "new-app"),
                ("build-info.json", "new-info"),
                ("Bot/Data/Plugins/OasisManager.Bridge.dll", "new-bridge"),
                ("Bot/Data/Plugins/OasisManager.Shared.dll", "new-shared"),
                ("README.md", "docs"),
                // Unsupported entries must be ignored and never extracted/overwritten.
                ("Bot/User/Settings.rs", "attacker-overwrite"),
                ("User/Default/Settings.rs", "attacker-overwrite"));

            var sha = HashVerifier.ComputeSha256(zipPath);
            var size = new FileInfo(zipPath).Length;
            var plan = new UpdatePlan
            {
                ManagerExePath = Path.Combine(install, "OasisManager.App.exe"),
                ZipPath = zipPath,
                ExpectedSha256 = sha,
                ExpectedSize = size,
                BotExecutablePath = Path.Combine(botDir, "OasisBot.exe"),
            };

            var result = UpdateApplier.Apply(plan);
            Assert.True(result.Success);
            Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "OasisManager.App.exe")));
            Assert.Equal("new-info", File.ReadAllText(Path.Combine(install, "build-info.json")));
            Assert.Equal("docs", File.ReadAllText(Path.Combine(install, "README.md")));
            Assert.Equal("new-bridge", File.ReadAllText(Path.Combine(plugins, "OasisManager.Bridge.dll")));
            Assert.Equal("new-shared", File.ReadAllText(Path.Combine(plugins, "OasisManager.Shared.dll")));
            // Updater not in package: untouched.
            Assert.Equal("old-updater", File.ReadAllText(Path.Combine(install, "OasisManager.Updater.exe")));
            // User data untouched.
            Assert.Equal("user-secret-must-stay", File.ReadAllText(Path.Combine(userProfile, "Settings.rs")));
            Assert.False(File.Exists(Path.Combine(botDir, "User", "Settings.rs.oasismanager")));
            Assert.False(Directory.Exists(Path.Combine(install, "User")));
            Assert.Contains(Path.Combine(install, "OasisManager.App.exe"), result.FilesUpdated);
            Assert.Contains(Path.Combine(plugins, "OasisManager.Bridge.dll"), result.FilesUpdated);
            Assert.Contains(Path.Combine(install, "OasisManager.App.exe"), result.FilesBackedUp);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UpdateApplier_updates_external_bot_folder_bridge_plugins()
    {
        var root = Path.Combine(Path.GetTempPath(), "OasisManagerExternal-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "OasisManager");
        var externalBot = Path.Combine(root, "OasisBot-Portable-2.10.1");
        var pending = Path.Combine(root, "pending");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(Path.Combine(externalBot, "Data", "Plugins"));
        Directory.CreateDirectory(pending);
        try
        {
            File.WriteAllText(Path.Combine(install, "OasisManager.App.exe"), "old-app");
            File.WriteAllText(Path.Combine(externalBot, "OasisBot.exe"), "bot");
            File.WriteAllText(Path.Combine(externalBot, "Data", "Plugins", "OasisManager.Bridge.dll"), "old-bridge");

            var zipPath = CreatePackage(
                pending,
                ("OasisManager.App.exe", "new-app"),
                ("Bot/Data/Plugins/OasisManager.Bridge.dll", "new-bridge"),
                ("Bot/Data/Plugins/OasisManager.Shared.dll", "new-shared"));
            var plan = new UpdatePlan
            {
                ManagerExePath = Path.Combine(install, "OasisManager.App.exe"),
                ZipPath = zipPath,
                ExpectedSha256 = HashVerifier.ComputeSha256(zipPath),
                ExpectedSize = new FileInfo(zipPath).Length,
                BotExecutablePath = Path.Combine(externalBot, "OasisBot.exe"),
            };

            UpdateApplier.Apply(plan);

            Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "OasisManager.App.exe")));
            Assert.Equal("new-bridge", File.ReadAllText(Path.Combine(externalBot, "Data", "Plugins", "OasisManager.Bridge.dll")));
            Assert.Equal("new-shared", File.ReadAllText(Path.Combine(externalBot, "Data", "Plugins", "OasisManager.Shared.dll")));
            Assert.False(Directory.Exists(Path.Combine(install, "Bot")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UpdateApplier_rejects_hash_mismatch_without_changing_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "OasisManagerHash-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "OasisManager");
        var pending = Path.Combine(root, "pending");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(pending);
        try
        {
            File.WriteAllText(Path.Combine(install, "OasisManager.App.exe"), "old-app");
            var zipPath = CreatePackage(pending, ("OasisManager.App.exe", "new-app"));
            var plan = new UpdatePlan
            {
                ManagerExePath = Path.Combine(install, "OasisManager.App.exe"),
                ZipPath = zipPath,
                ExpectedSha256 = new string('0', 64),
                ExpectedSize = new FileInfo(zipPath).Length,
            };

            var ex = Assert.Throws<UpdateException>(() => UpdateApplier.Apply(plan));
            Assert.Equal(ErrorCodes.HashMismatch, ex.Code);
            Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "OasisManager.App.exe")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("/OasisManager.App.exe")]
    [InlineData("../OasisManager.App.exe")]
    [InlineData("Bot/../../evil.exe")]
    [InlineData("C:/Windows/System32/evil.exe")]
    [InlineData("Bot\\User\\Settings.rs")]
    public void NormalizeEntryPath_rejects_traversal_and_unsafe_entries(string entry)
    {
        if (entry == "Bot\\User\\Settings.rs")
        {
            // Backslashes are normalized; this is a valid relative path but not a whitelisted entry.
            Assert.Equal("Bot/User/Settings.rs", UpdateApplier.NormalizeEntryPath(entry));
            Assert.False(UpdateApplier.IsAllowedEntry("Bot/User/Settings.rs"));
        }
        else
        {
            Assert.Throws<UpdateException>(() => UpdateApplier.NormalizeEntryPath(entry));
        }
    }

    [Fact]
    public void UpdateApplier_rejects_zip_containing_path_traversal_entry()
    {
        var root = Path.Combine(Path.GetTempPath(), "OasisManagerZipSlip-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "OasisManager");
        var pending = Path.Combine(root, "pending");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(pending);
        try
        {
            File.WriteAllText(Path.Combine(install, "OasisManager.App.exe"), "old-app");
            var outsideTarget = Path.Combine(root, "escaped.txt");
            var zipPath = CreatePackage(
                pending,
                ("OasisManager.App.exe", "new-app"),
                ("../escaped.txt", "pwned"));
            var plan = new UpdatePlan
            {
                ManagerExePath = Path.Combine(install, "OasisManager.App.exe"),
                ZipPath = zipPath,
                ExpectedSha256 = HashVerifier.ComputeSha256(zipPath),
                ExpectedSize = new FileInfo(zipPath).Length,
            };

            var ex = Assert.Throws<UpdateException>(() => UpdateApplier.Apply(plan));
            Assert.Equal(ErrorCodes.InvalidPackage, ex.Code);
            Assert.False(File.Exists(outsideTarget));
            Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "OasisManager.App.exe")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
