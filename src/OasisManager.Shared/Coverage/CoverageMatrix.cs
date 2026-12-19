using System;
using System.Collections.Generic;
using System.Linq;
using OasisManager.Shared.Settings;

namespace OasisManager.Shared.Coverage;

public static class CoverageStatus
{
    /// <summary>Fully implemented as a custom Manager page / Bridge action.</summary>
    public const string Custom = "custom";

    /// <summary>Partially implemented: some settings/actions via Bridge, the rest stays in the Original Bot UI.</summary>
    public const string Partial = "partial";

    /// <summary>Not migrated; available only through the embedded Original Bot window.</summary>
    public const string OriginalOnly = "original-only";
}

public sealed class CoverageEntry
{
    public string Area { get; set; }
    public string Feature { get; set; }
    public string Status { get; set; }
    public string Details { get; set; }
}

public sealed class CoverageReport
{
    public List<CoverageEntry> Entries { get; set; } = new();
    public int CustomCount { get; set; }
    public int PartialCount { get; set; }
    public int OriginalOnlyCount { get; set; }
    public string Statement { get; set; }
}

/// <summary>
/// Honest, hand-maintained coverage matrix. Do not change an entry to "custom" unless the
/// Manager really implements it end-to-end and it has been verified.
/// </summary>
public static class CoverageMatrix
{
    public static CoverageReport Build()
    {
        var general = SettingsCatalog.All(SettingsGroup.General).Count();
        var skills = SettingsCatalog.All(SettingsGroup.Skills).Count();
        var protection = SettingsCatalog.All(SettingsGroup.Protection).Count();

        var entries = new List<CoverageEntry>
        {
            new() { Area = "Manager", Feature = "Dashboard & status", Status = CoverageStatus.Custom, Details = "Live status from the Bridge: process, connection, character, bot state, botbase and status text." },
            new() { Area = "Manager", Feature = "Profiles", Status = CoverageStatus.Custom, Details = "Add, remove, rename and switch profiles. Each profile gets its own User folder under %LOCALAPPDATA%\\OasisManager\\Profiles." },
            new() { Area = "Manager", Feature = "Process controls", Status = CoverageStatus.Custom, Details = "Launch OasisBot, Start bot, Stop bot, Open/Show/Hide Original UI. Start bot never launches a second process." },
            new() { Area = "Manager", Feature = "Original Bot window", Status = CoverageStatus.Custom, Details = "The real OasisBot main window is embedded inside the Manager. If embedding fails, Show/Hide controls the separate window instead." },
            new() { Area = "Manager", Feature = "Logs", Status = CoverageStatus.Custom, Details = "Operational activity log written by the Manager and Bridge events. The full in-game/bot log stays in the Original Bot Log tab." },
            new() { Area = "Manager", Feature = "Automatic updates", Status = CoverageStatus.Custom, Details = "Checks the latest-update release, verifies SHA-256, applies the update after exit and restarts the Manager." },
            new() { Area = "Manager", Feature = "Coverage page", Status = CoverageStatus.Custom, Details = "This matrix; shows what is custom-built and what is not." },

            new() { Area = "Bridge", Feature = "system.* operations", Status = CoverageStatus.Custom, Details = "status, startBot, stopBot, processInfo over an authenticated local Named Pipe (newline-delimited JSON)." },
            new() { Area = "Bridge", Feature = "Events", Status = CoverageStatus.Custom, Details = "character.loaded, bot.started, bot.stopped, connection.disconnected, status.changed." },

            new() { Area = "General", Feature = "General settings", Status = CoverageStatus.Partial, Details = $"{general} whitelisted boolean/integer settings are editable. Accounts manager, auto-login credentials, captcha value, client type, Silkroad path, pending-window controls and other options remain Original Bot only." },
            new() { Area = "Skills", Feature = "Skills settings", Status = CoverageStatus.Partial, Details = $"{skills} switches and numbers are editable. Attack skill list/order, buff list, imbue, selected mastery, teleport skill, resurrection skill, monster types and skill pickers remain Original Bot only." },
            new() { Area = "Protection", Feature = "Protection settings", Status = CoverageStatus.Partial, Details = $"{protection} switches and numbers are editable. HP/MP/bad-status skill pickers and any control not listed in the catalog remain Original Bot only." },

            new() { Area = "OasisBot", Feature = "General (full page)", Status = CoverageStatus.OriginalOnly, Details = "Use Original Bot → General for accounts, client setup and every option not in the custom page." },
            new() { Area = "OasisBot", Feature = "Skills (full page)", Status = CoverageStatus.OriginalOnly, Details = "Skill pickers and lists are only in the embedded Original Bot window." },
            new() { Area = "OasisBot", Feature = "Protection (full page)", Status = CoverageStatus.OriginalOnly, Details = "Skill pickers are only in the embedded Original Bot window." },
            new() { Area = "OasisBot", Feature = "Inventory, Map, Party, Quest, Chat, Log, Command Center, Statistics, Server Info, Python plugins", Status = CoverageStatus.OriginalOnly, Details = "No custom Manager page is implemented for these plugins; use the embedded Original Bot window." },
            new() { Area = "OasisBot", Feature = "Botbases (Training, Alchemy, Lure, Trade)", Status = CoverageStatus.OriginalOnly, Details = "Botbase pages and their settings are only in the embedded Original Bot window. Starting/stopping the selected botbase is supported through system.startBot/stopBot." },
            new() { Area = "OasisBot", Feature = "Scripts & recording", Status = CoverageStatus.OriginalOnly, Details = "Use the embedded Original Bot window." },
            new() { Area = "OasisBot", Feature = "Login, captcha and character selection", Status = CoverageStatus.OriginalOnly, Details = "The Manager deliberately does not automate login, captcha, passwords or character selection. Log in through the embedded Original Bot window." },
        };

        return new CoverageReport
        {
            Entries = entries,
            CustomCount = entries.Count(e => e.Status == CoverageStatus.Custom),
            PartialCount = entries.Count(e => e.Status == CoverageStatus.Partial),
            OriginalOnlyCount = entries.Count(e => e.Status == CoverageStatus.OriginalOnly),
            Statement = "The Manager is not full parity with OasisBot. It provides custom Dashboard, Profiles, General/Skills/Protection subsets, Logs, Coverage, Original Bot embedding and Auto-update. Everything else is available through the embedded Original Bot window. Login/captcha/character selection is never automated.",
        };
    }
}
