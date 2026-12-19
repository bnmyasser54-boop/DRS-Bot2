using System;
using System.Collections.Generic;
using System.Linq;
using OasisManager.Shared.Coverage;
using OasisManager.Shared.Settings;
using Xunit;

namespace OasisManager.Tests;

public class SettingsCatalogTests
{
    private static readonly SettingsGroup[] Groups =
    {
        SettingsGroup.General, SettingsGroup.Skills, SettingsGroup.Protection,
    };

    [Fact]
    public void All_setting_names_and_config_keys_are_unique()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in Groups)
        {
            foreach (var setting in SettingsCatalog.All(group))
            {
                Assert.True(names.Add(setting.Name), $"Duplicate setting name: {setting.Name}");
                Assert.True(keys.Add(setting.ConfigKey), $"Duplicate config key: {setting.ConfigKey}");
                Assert.False(string.IsNullOrWhiteSpace(setting.Label));
            }
        }
    }

    [Fact]
    public void Setting_names_are_camel_case_and_keys_are_namespaced()
    {
        foreach (var group in Groups)
        {
            foreach (var setting in SettingsCatalog.All(group))
            {
                Assert.False(string.IsNullOrWhiteSpace(setting.Name));
                Assert.Equal(char.ToLowerInvariant(setting.Name[0]), setting.Name[0]);
                Assert.StartsWith("RSBot.", setting.ConfigKey);
            }
        }
    }

    [Fact]
    public void Int_settings_have_valid_ranges()
    {
        foreach (var group in Groups)
        {
            foreach (var setting in SettingsCatalog.All(group).Where(s => s.Kind == SettingKind.Int))
            {
                Assert.True(setting.HasRange);
                Assert.True(setting.Min >= 0);
                Assert.True(setting.Max > setting.Min, $"{setting.Name} has an invalid range.");
            }
        }
    }

    [Fact]
    public void Each_group_has_sections_with_settings()
    {
        foreach (var group in Groups)
        {
            var sections = SettingsCatalog.GetSections(group);
            Assert.NotEmpty(sections);
            foreach (var section in sections)
            {
                Assert.NotEmpty(section.Settings);
                Assert.False(string.IsNullOrWhiteSpace(section.Title));
            }
            Assert.Equal(
                sections.SelectMany(s => s.Settings).Count(),
                SettingsCatalog.All(group).Count());
        }
        Assert.True(SettingsCatalog.TotalCount > 50);
    }

    [Fact]
    public void Group_names_roundtrip_and_unknown_is_rejected()
    {
        foreach (var group in Groups)
        {
            var name = SettingsCatalog.GroupName(group);
            Assert.True(SettingsCatalog.TryParseGroup(name, out var parsed));
            Assert.Equal(group, parsed);
        }
        Assert.False(SettingsCatalog.TryParseGroup("system", out _));
        Assert.False(SettingsCatalog.TryParseGroup("", out _));
    }

    [Fact]
    public void Lookup_returns_only_whitelisted_settings()
    {
        var general = SettingsCatalog.GetLookup(SettingsGroup.General);
        Assert.True(general.ContainsKey("startBot"));
        Assert.False(general.ContainsKey("staticCaptcha"));
        Assert.False(general.ContainsKey("autoLoginPassword"));
        Assert.Equal("RSBot.General.StartBot", general["startBot"].ConfigKey);

        var skills = SettingsCatalog.GetLookup(SettingsGroup.Skills);
        Assert.True(skills.ContainsKey("useSkillsInOrder"));
        Assert.False(skills.ContainsKey("selectedMastery"));

        var protection = SettingsCatalog.GetLookup(SettingsGroup.Protection);
        Assert.True(protection.ContainsKey("useUniversalPills"));
        Assert.False(protection.ContainsKey("HpSkill"));
    }

    [Fact]
    public void Coverage_matrix_is_honest_and_uses_known_statuses()
    {
        var report = CoverageMatrix.Build();
        Assert.NotEmpty(report.Entries);
        Assert.True(report.CustomCount > 0);
        Assert.True(report.PartialCount >= 3);
        Assert.True(report.OriginalOnlyCount > 0);
        Assert.Contains("not full parity", report.Statement, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Original Bot", report.Statement, StringComparison.OrdinalIgnoreCase);

        foreach (var entry in report.Entries)
        {
            Assert.Contains(entry.Status, new[]
            {
                CoverageStatus.Custom, CoverageStatus.Partial, CoverageStatus.OriginalOnly,
            });
            Assert.False(string.IsNullOrWhiteSpace(entry.Area));
            Assert.False(string.IsNullOrWhiteSpace(entry.Feature));
            Assert.False(string.IsNullOrWhiteSpace(entry.Details));
        }

        // General, Skills and Protection must never be advertised as fully custom.
        Assert.All(
            report.Entries.Where(e => e.Area == "General" || e.Area == "Skills" || e.Area == "Protection"),
            e => Assert.Equal(CoverageStatus.Partial, e.Status));
    }
}
