using System.Text.Json;
using Dalamud.Plugin;
using Settings = LocalToolkit.Configuration;

namespace LocalToolkit.WinMan;

internal sealed class OverlapAccess(IDalamudPluginInterface pi, ToolboxPreferences preferences)
{
    internal sealed record Provider(string Version, Guid Id);
    private readonly DailyFeatureAccess daily = new(pi);
    private readonly NavigationFeatureAccess navigation = new(pi);
    private readonly UtilityFeatureAccess utilities = new(pi);
    private readonly DutyFeatureAccess duty = new(pi);
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<int> radar = pi.GetIpcSubscriber<int>("Dredgen.State.v1");

    internal Dictionary<string, Provider> Providers()
    {
        var providers = new Dictionary<string, Provider>(StringComparer.Ordinal);
        foreach (var group in pi.InstalledPlugins.Where(p => p != null).GroupBy(p => p.InternalName))
        {
            if (group.Count() != 1 || group.Single() is not { IsLoaded: true, IsDev: false } plugin ||
                plugin.Manifest is not { ScheduledForDeletion: false } manifest) continue;
            providers[group.Key] = new(plugin.Version.ToString(), manifest.WorkingPluginId);
        }
        // AG is a development plugin on this installation. Its validated preference fields are
        // independent of the installed file version and survive our own upgrades.
        providers["LocalToolkit"] = new("1.0", Guid.Empty);
        return providers;
    }

    internal static void ProjectSettings(Dictionary<string, bool> values, Settings settings)
    {
        values["LocalToolkit.SkipStartupScreens"] = settings.SkipStartupScreens;
        values["LocalToolkit.PveAutoAttack"] = settings.PveAutoAttack;
        values["LocalToolkit.AutoSprint"] = settings.AutoSprint;
        values["LocalToolkit.AutoBestGearset"] = settings.AutoBestGearset;
        values["LocalToolkit.AutoTankStanceOnDutyEntry"] = settings.AutoTankStanceOnDutyEntry;
        values["LocalToolkit.PreventIdleLogout"] = settings.PreventIdleLogout;
        values["LocalToolkit.SkipExitCountdown"] = settings.SkipExitCountdown;
        values["LocalToolkit.AutoStoreGlamourOutfits"] = settings.AutoStoreGlamourOutfits;
        values["LocalToolkit.AutoStoreCabinetItems"] = settings.AutoStoreCabinetItems;
        values["LocalToolkit.AllianceHealing"] = settings.AllianceHealing;
    }

    internal void AddPreferences(Dictionary<string, bool> values)
    {
        ProjectSettings(values, preferences.Current);
        ProjectDredgen(values, DredgenBridge.Snapshot(radar));
    }

    internal static void ProjectDredgen(Dictionary<string, bool> values, int state)
    {
        // Development plugins are absent from the installed-plugin disk scan.
        if (state < 0)
        {
            values.Remove("Dredgen");
            values.Remove("Dredgen.Radar");
            return;
        }
        values["Dredgen"] = true;
        values["Dredgen.Radar"] = DredgenBridge.Value(state, "radar") == true && DredgenBridge.Value(state, "hud") == true;
    }
    internal string? Profile(string key) => key == "AutoDuty.Repair" ? duty.Identity() : null;

    internal bool? Read(string key)
    {
        var (plugin, option) = Split(key);
        if (plugin is "LocalToolkit" or "Dredgen")
        {
            Dictionary<string, bool> fields = [];
            AddPreferences(fields);
            return fields.TryGetValue(key, out var on) ? on : null;
        }
        return plugin switch
        {
            "DailyRoutines" when !preferences.Current.DailyMaintenance => daily.Read(option),
            "MappingTheRealm" or "Navex" or "vnavmesh" => navigation.Read(plugin, option),
            "AutoHook" or "Questionable" => utilities.Read(plugin, option),
            "AutoDuty" => duty.Read(plugin, option),
            _ => null,
        };
    }

    internal bool CanChange(string key)
    {
        if (!OverlapLedger.Keys.Contains(key)) return false;
        var (plugin, option) = Split(key);
        return plugin switch
        {
            "DailyRoutines" => !preferences.Current.DailyMaintenance && daily.CanChange(option),
            "Navex" or "vnavmesh" => navigation.CanChange(plugin, option),
            "AutoHook" or "Questionable" => utilities.CanChange(plugin, option),
            "AutoDuty" => duty.Identity() != null && duty.CanChange(plugin, option),
            "LocalToolkit" => true,
            _ => false,
        };
    }

    internal void Apply(FeatureBackup backup, bool desired)
    {
        var key = backup.Key;
        var (plugin, option) = Split(key);
        if (!CanChange(key) || Read(key) != !desired || Profile(key) != backup.Profile) throw new InvalidOperationException();
        switch (plugin)
        {
            case "DailyRoutines": daily.Set(option, desired); break;
            case "Navex": case "vnavmesh": navigation.Set(plugin, option, desired); break;
            case "AutoHook": case "Questionable": utilities.Set(plugin, option, desired); break;
            case "AutoDuty": duty.Set(plugin, option, desired, backup.Profile!); break;
            case "LocalToolkit": preferences.Update(c =>
            {
                switch (option)
                {
                    case "PveAutoAttack": c.PveAutoAttack = desired; break;
                    case "AutoSprint": c.AutoSprint = desired; break;
                    case "AutoBestGearset": c.AutoBestGearset = desired; break;
                    case "AutoTankStanceOnDutyEntry": c.AutoTankStanceOnDutyEntry = desired; break;
                    case "PreventIdleLogout": c.PreventIdleLogout = desired; break;
                    case "SkipExitCountdown": c.SkipExitCountdown = desired; break;
                    default: throw new InvalidOperationException();
                }
            }); break;
            default: throw new InvalidOperationException();
        }
    }

    private static (string, string) Split(string key)
    {
        var dot = key.IndexOf('.');
        return (key[..dot], key[(dot + 1)..]);
    }

    internal static bool? ReadSaved(string directory, FeatureBackup backup)
    {
        var (plugin, option) = Split(backup.Key);
        if (plugin != "LocalToolkit")
        {
            var flags = OverlapSnapshot.Read(directory, new() { [plugin] = backup.Version });
            return flags.TryGetValue(backup.Key, out var flag) ? flag : null;
        }
        try
        {
            using var input = new FileStream(Path.Combine(directory, "LocalToolkit.json"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.TryGetProperty(option, out var value) && value.ValueKind is JsonValueKind.False or JsonValueKind.True)
                return value.GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }
}
