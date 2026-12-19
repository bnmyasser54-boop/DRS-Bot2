using System;
using System.Collections.Generic;
using System.Linq;

namespace OasisManager.Shared.Settings;

public enum SettingKind
{
    Bool,
    Int,
}

/// <summary>
/// Describes one setting that the Manager is allowed to read/update through the Bridge.
/// The config key is the exact key used by OasisBot 2.10.1's GlobalConfig / PlayerConfig.
/// Defaults mirror the designer defaults of the matching OasisBot 2.10.1 view.
/// </summary>
public sealed class SettingDescriptor
{
    public SettingDescriptor(
        string name,
        string configKey,
        SettingKind kind,
        string label,
        object defaultValue,
        string description = null,
        int min = 0,
        int max = 0)
    {
        Name = name;
        ConfigKey = configKey;
        Kind = kind;
        Label = label;
        DefaultValue = defaultValue;
        Description = description;
        Min = min;
        Max = max;
    }

    /// <summary>Short camelCase name used on the wire.</summary>
    public string Name { get; }

    /// <summary>Exact RSBot config key (e.g. RSBot.General.StartBot).</summary>
    public string ConfigKey { get; }

    public SettingKind Kind { get; }

    public string Label { get; }

    public string Description { get; }

    /// <summary>Designer default value (<see cref="bool"/> for Bool settings, <see cref="int"/> for Int settings).</summary>
    public object DefaultValue { get; }

    public int Min { get; }

    public int Max { get; }

    public bool HasRange => Kind == SettingKind.Int;

    public bool DefaultBool => DefaultValue is bool value && value;

    public int DefaultInt => DefaultValue is int value ? value : 0;
}

public sealed class SettingSection
{
    public SettingSection(string id, string title, string description, IReadOnlyList<SettingDescriptor> settings)
    {
        Id = id;
        Title = title;
        Description = description;
        Settings = settings;
    }

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public IReadOnlyList<SettingDescriptor> Settings { get; }
}

public enum SettingsGroup
{
    General,
    Skills,
    Protection,
}

/// <summary>
/// Whitelist of settings supported by the custom Manager pages. Anything not listed here is
/// intentionally left to the embedded Original Bot UI and reported as such on the Coverage page.
/// </summary>
public static class SettingsCatalog
{
    private static SettingDescriptor B(string name, string key, string label, bool defaultValue = false, string description = null) =>
        new(name, key, SettingKind.Bool, label, defaultValue, description);

    private static SettingDescriptor I(string name, string key, string label, int min, int max, int defaultValue = 0, string description = null) =>
        new(name, key, SettingKind.Int, label, defaultValue, description, min, max);

    private static readonly IReadOnlyList<SettingSection> GeneralSections = new[]
    {
        new SettingSection(
            "login",
            "Login & connection",
            "Controls how OasisBot logs back in after a disconnect. Account credentials and captcha answers are never sent through the Bridge; edit them in the Original Bot window.",
            new[]
            {
                B("enableAutomatedLogin", "RSBot.General.EnableAutomatedLogin", "Enable automated login"),
                B("enableStaticCaptcha", "RSBot.General.EnableStaticCaptcha", "Use static captcha answer"),
                B("enableLoginDelay", "RSBot.General.EnableLoginDelay", "Enable login delay"),
                I("loginDelay", "RSBot.General.LoginDelay", "Login delay (seconds)", 0, 600, 3),
                B("enableWaitAfterDC", "RSBot.General.EnableWaitAfterDC", "Wait before reconnect after disconnect"),
                I("waitAfterDC", "RSBot.General.WaitAfterDC", "Disconnect wait (minutes)", 0, 1440, 3),
                B("stayConnected", "RSBot.General.StayConnected", "Stay connected"),
            }),
        new SettingSection(
            "client",
            "Character & client window",
            "Character selection and game client window behaviour.",
            new[]
            {
                B("characterAutoSelect", "RSBot.General.CharacterAutoSelect", "Auto select character"),
                B("characterAutoSelectFirst", "RSBot.General.CharacterAutoSelectFirst", "Select first character", true),
                B("characterAutoSelectHigher", "RSBot.General.CharacterAutoSelectHigher", "Select highest level character"),
                B("hideOnStartClient", "RSBot.General.HideOnStartClient", "Hide client on start"),
                B("trayWhenMinimize", "RSBot.General.TrayWhenMinimize", "Minimize to tray"),
            }),
        new SettingSection(
            "bot",
            "Bot & login queue",
            "Bot auto-start and pending login queue behaviour.",
            new[]
            {
                B("startBot", "RSBot.General.StartBot", "Start bot automatically after login"),
                B("useReturnScroll", "RSBot.General.UseReturnScroll", "Use return scroll"),
                B("autoHidePendingWindow", "RSBot.General.AutoHidePendingWindow", "Hide pending window automatically"),
                B("pendingEnableQueueLogs", "RSBot.General.PendingEnableQueueLogs", "Log queue status"),
                B("enableQueueNotification", "RSBot.General.EnableQueueNotification", "Queue notifications"),
                I("queueLeft", "RSBot.General.QueueLeft", "Queue refresh (seconds)", 0, 1440, 0),
            }),
    };

    private static readonly IReadOnlyList<SettingSection> SkillsSections = new[]
    {
        new SettingSection(
            "attacks",
            "Attacking skills",
            "Basic attack behaviour. The attack skill list, order and target monster types are only available in the Original Bot window.",
            new[]
            {
                B("useSkillsInOrder", "RSBot.Skills.checkUseSkillsInOrder", "Use attack skills in order"),
                B("noAttack", "RSBot.Skills.checkBoxNoAttack", "Do not attack"),
                B("useDefaultAttack", "RSBot.Skills.checkUseDefaultAttack", "Use default attack", true),
                B("warlockMode", "RSBot.Skills.checkWarlockMode", "Warlock mode"),
                B("useTeleportSkill", "RSBot.Skills.checkUseTeleportSkill", "Use teleport skill"),
            }),
        new SettingSection(
            "buffs",
            "Buff skills",
            "When buff skills are cast. Buff selection and imbue are only available in the Original Bot window.",
            new[]
            {
                B("castBuffsBetweenAttacks", "RSBot.Skills.checkCastBuffsBetweenAttacks", "Cast buffs between attacks"),
                B("castBuffsDuringWalkBack", "RSBot.Skills.checkCastBuffsDuringWalkBack", "Cast buffs while walking back", true),
                B("castBuffsInTowns", "RSBot.Skills.checkCastBuffsInTowns", "Cast buffs in town"),
            }),
        new SettingSection(
            "resurrection",
            "Automated resurrection",
            "Resurrection behaviour. The resurrection skill picker stays in the Original Bot window.",
            new[]
            {
                B("acceptResurrection", "RSBot.Skills.checkAcceptResurrection", "Accept resurrection requests", true),
                B("resurrectParty", "RSBot.Skills.checkResurrectParty", "Resurrect party members"),
                I("resRadius", "RSBot.Skills.numResRadius", "Resurrection radius", 0, 100, 100),
                I("resDelay", "RSBot.Skills.numResDelay", "Resurrection delay", 0, 600, 120),
            }),
        new SettingSection(
            "mastery",
            "Mastery",
            "Automatic mastery handling. The selected mastery is only available in the Original Bot window.",
            new[]
            {
                B("learnMastery", "RSBot.Skills.checkLearnMastery", "Learn mastery automatically"),
                B("learnMasteryBotStopped", "RSBot.Skills.checkLearnMasteryBotStopped", "Learn mastery while bot is stopped"),
                I("masteryGap", "RSBot.Skills.numMasteryGap", "Mastery level gap", 0, 200, 0),
            }),
    };

    private static readonly IReadOnlyList<SettingSection> ProtectionSections = new[]
    {
        new SettingSection(
            "player",
            "Player recovery",
            "Health, mana and status recovery. Skill pickers (HP/MP/bad status) are only available in the Original Bot window.",
            new[]
            {
                B("useUniversalPills", "RSBot.Protection.checkUseUniversalPills", "Use universal pills", true),
                B("useHPPotionsPlayer", "RSBot.Protection.checkUseHPPotionsPlayer", "Use HP potions", true),
                B("useMPPotionsPlayer", "RSBot.Protection.checkUseMPPotionsPlayer", "Use MP potions", true),
                B("useVigorHP", "RSBot.Protection.checkUseVigorHP", "Use HP vigor potions"),
                B("useVigorMP", "RSBot.Protection.checkUseVigorMP", "Use MP vigor potions"),
                B("useSkillHP", "RSBot.Protection.checkUseSkillHP", "Use healing skill"),
                B("useSkillMP", "RSBot.Protection.checkUseSkillMP", "Use mana skill"),
                B("useBadStatusSkill", "RSBot.Protection.checkUseBadStatusSkill", "Use bad status skill"),
                I("playerHPPotionMin", "RSBot.Protection.numPlayerHPPotionMin", "HP potion threshold (%)", 0, 100, 75),
                I("playerMPPotionMin", "RSBot.Protection.numPlayerMPPotionMin", "MP potion threshold (%)", 0, 100, 75),
                I("playerHPVigorPotionMin", "RSBot.Protection.numPlayerHPVigorPotionMin", "HP vigor threshold (%)", 0, 100, 50),
                I("playerMPVigorPotionMin", "RSBot.Protection.numPlayerMPVigorPotionMin", "MP vigor threshold (%)", 0, 100, 50),
                I("playerSkillHPMin", "RSBot.Protection.numPlayerSkillHPMin", "Healing skill threshold (%)", 0, 100, 50),
                I("playerSkillMPMin", "RSBot.Protection.numPlayerSkillMPMin", "Mana skill threshold (%)", 0, 100, 50),
            }),
        new SettingSection(
            "pet",
            "Pet & mount",
            "Pet/mount recovery and attack pet behaviour.",
            new[]
            {
                B("usePetHP", "RSBot.Protection.checkUsePetHP", "Heal attack pet", true),
                B("useHGP", "RSBot.Protection.checkUseHGP", "Use HGP", true),
                B("useAbnormalStatePotion", "RSBot.Protection.checkUseAbnormalStatePotion", "Use abnormal state potion", true),
                B("reviveAttackPet", "RSBot.Protection.checkReviveAttackPet", "Revive attack pet"),
                B("useMountHP", "RSBot.Protection.checkUseMountHP", "Heal mount"),
                B("autoSummonAttackPet", "RSBot.Protection.checkAutoSummonAttackPet", "Auto summon attack pet"),
                I("petMinHP", "RSBot.Protection.numPetMinHP", "Pet HP threshold (%)", 0, 100, 80),
                I("petMinHGP", "RSBot.Protection.numPetMinHGP", "Pet HGP threshold (%)", 0, 100, 90),
            }),
        new SettingSection(
            "town",
            "Return to town",
            "When OasisBot should return to town.",
            new[]
            {
                B("levelUp", "RSBot.Protection.checkLevelUp", "Level up"),
                B("fullPetInventory", "RSBot.Protection.checkFullPetInventory", "Pet inventory full"),
                B("noMPPotions", "RSBot.Protection.checkNoMPPotions", "No MP potions left"),
                B("noHPPotions", "RSBot.Protection.checkNoHPPotions", "No HP potions left"),
                B("durability", "RSBot.Protection.checkDurability", "Low durability"),
                B("dead", "RSBot.Protection.checkDead", "Dead"),
                B("inventory", "RSBot.Protection.checkInventory", "Inventory full"),
                B("noArrows", "RSBot.Protection.checkNoArrows", "No arrows left"),
                B("stopBotOnReturnToTown", "RSBot.Protection.checkStopBotOnReturnToTown", "Stop bot after returning to town"),
                B("shardFatigue", "RSBot.Protection.checkShardFatigue", "Fatigue / shard limit"),
                I("hPPotionsLeft", "RSBot.Protection.numHPPotionsLeft", "HP potions left", 0, 9999, 15),
                I("mPPotionsLeft", "RSBot.Protection.numMPPotionsLeft", "MP potions left", 0, 9999, 15),
                I("deadTimeout", "RSBot.Protection.numDeadTimeout", "Dead timeout", 0, 3600, 30),
                I("shardFatigueMinToDC", "RSBot.Protection.numShardFatigueMinToDC", "Fatigue disconnect threshold", 0, 9999, 15),
            }),
        new SettingSection(
            "stats",
            "Stat points",
            "Automatic stat point allocation.",
            new[]
            {
                B("incStr", "RSBot.Protection.checkIncStr", "Increase Strength"),
                B("incInt", "RSBot.Protection.checkIncInt", "Increase Intelligence"),
                B("incBotStopped", "RSBot.Protection.checkIncBotStopped", "Allocate while bot is stopped", true),
                I("numIncStr", "RSBot.Protection.numIncStr", "Strength points", 0, 1000, 0),
                I("numIncInt", "RSBot.Protection.numIncInt", "Intelligence points", 0, 1000, 0),
            }),
    };

    private static readonly IReadOnlyDictionary<string, SettingDescriptor> GeneralLookup = BuildLookup(GeneralSections);
    private static readonly IReadOnlyDictionary<string, SettingDescriptor> SkillsLookup = BuildLookup(SkillsSections);
    private static readonly IReadOnlyDictionary<string, SettingDescriptor> ProtectionLookup = BuildLookup(ProtectionSections);

    private static IReadOnlyDictionary<string, SettingDescriptor> BuildLookup(IEnumerable<SettingSection> sections)
    {
        var dict = new Dictionary<string, SettingDescriptor>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            foreach (var setting in section.Settings)
            {
                if (dict.ContainsKey(setting.Name))
                    throw new InvalidOperationException($"Duplicate setting name '{setting.Name}'.");
                if (section.Settings.Any(s => string.Equals(s.ConfigKey, setting.ConfigKey, StringComparison.Ordinal) && !ReferenceEquals(s, setting)))
                    throw new InvalidOperationException($"Duplicate config key '{setting.ConfigKey}'.");
                ValidateDefault(setting);
                dict.Add(setting.Name, setting);
            }
        }
        return dict;
    }

    private static void ValidateDefault(SettingDescriptor setting)
    {
        if (setting.Kind == SettingKind.Bool)
        {
            if (setting.DefaultValue is not bool)
                throw new InvalidOperationException($"Bool setting '{setting.Name}' must have a bool default.");
        }
        else
        {
            if (setting.DefaultValue is not int defaultInt)
                throw new InvalidOperationException($"Int setting '{setting.Name}' must have an int default.");
            if (defaultInt < setting.Min || defaultInt > setting.Max)
                throw new InvalidOperationException($"Int setting '{setting.Name}' default {defaultInt} is outside [{setting.Min}, {setting.Max}].");
        }
    }

    public static IReadOnlyList<SettingSection> GetSections(SettingsGroup group) => group switch
    {
        SettingsGroup.General => GeneralSections,
        SettingsGroup.Skills => SkillsSections,
        SettingsGroup.Protection => ProtectionSections,
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    public static IReadOnlyDictionary<string, SettingDescriptor> GetLookup(SettingsGroup group) => group switch
    {
        SettingsGroup.General => GeneralLookup,
        SettingsGroup.Skills => SkillsLookup,
        SettingsGroup.Protection => ProtectionLookup,
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    public static IEnumerable<SettingDescriptor> All(SettingsGroup group) =>
        GetSections(group).SelectMany(s => s.Settings);

    public static int TotalCount => GeneralLookup.Count + SkillsLookup.Count + ProtectionLookup.Count;

    public static string GroupName(SettingsGroup group) => group switch
    {
        SettingsGroup.General => "general",
        SettingsGroup.Skills => "skills",
        SettingsGroup.Protection => "protection",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    public static bool TryParseGroup(string groupName, out SettingsGroup group)
    {
        switch (groupName)
        {
            case "general":
                group = SettingsGroup.General;
                return true;
            case "skills":
                group = SettingsGroup.Skills;
                return true;
            case "protection":
                group = SettingsGroup.Protection;
                return true;
            default:
                group = default;
                return false;
        }
    }
}
