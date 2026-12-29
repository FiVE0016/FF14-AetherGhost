using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin;

namespace LocalToolkit.WinMan;

// Only the single Between repair toggle in an unambiguous AutoDuty profile.
// In particular, no index is stable across loop reorderings and the Pre repair is a separate action.
internal sealed class DutyFeatureAccess(IDalamudPluginInterface pi)
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Version Supported = new(0, 0, 0, 409);
    private sealed record Repair(string Identity, object Target, Func<bool> Read, Action<bool> Write, Action Save);

    private static object? Property(object obj, string name) => obj.GetType().GetProperty(name, Instance)?.GetValue(obj);
    private static object? Field(object obj, string name) => obj.GetType().GetField(name, Instance)?.GetValue(obj);
    private static object? Shared(Type type, string name) => type.GetProperty(name, Static)?.GetValue(null);

    private static Repair? Locate(object root, Type repairType, Action save)
    {
        // AutoDuty registers an additional synthetic Bare profile. Never target that profile.
        if (Property(root, "ActiveProfileGuid") is not Guid id || id == Guid.Empty || id == Guid.AllBitsSet ||
            Property(root, "ConfigGuids") is not IEnumerable<Guid> ids ||
            !ids.Where(g => g != Guid.AllBitsSet).SequenceEqual([id]) ||
            Property(root, "ActiveProfile") is not { } active || Field(active, "guid") is not Guid guid || guid != id ||
            Field(root, "profileData") is not IEnumerable stored ||
            !stored.Cast<object>().SequenceEqual([active], ReferenceEqualityComparer.Instance) ||
            Field(active, "Config") is not { } config || Property(config, "Loop") is not { } loop) return null;
        object[] Actions(string phase)
        {
            if (Property(loop, phase) is not { } group || Property(group, "Actions") is not IEnumerable actions)
                throw new MissingMemberException(phase);
            return actions.Cast<object>().Where(a => a.GetType() == repairType).ToArray();
        }
        if (Property(loop, "Between") is not { } between || Property(between, "Enabled") is not true ||
            Actions("Pre") is not [var pre] || Property(pre, "Enabled") is not false ||
            Actions("Termination").Length != 0 || Actions("Between") is not [var target] ||
            Property(target, "Locked") is not false || Property(target, "AutoRepairPct") is not uint pct || pct > 99 ||
            Property(target, "AutoRepairSelf") is not bool self || Property(target, "EnabledOnlyWhenQueuing") is not bool queue ||
            repairType.GetProperty("Enabled", Instance) is not { GetMethod.IsPublic: true, SetMethod.IsPublic: true } flag ||
            flag.PropertyType != typeof(bool)) return null;
        var identity = FormattableString.Invariant($"Between.{id:N}.{pct}.{self}.{queue}");
        return new(identity, target, flag.GetMethod.CreateDelegate<Func<bool>>(target),
            flag.SetMethod.CreateDelegate<Action<bool>>(target), save);
    }

    private Repair? Bind()
    {
        try
        {
            var exposed = pi.InstalledPlugins.SingleOrDefault(p => p.InternalName == "AutoDuty");
            if (exposed is not { IsLoaded: true, IsDev: false } || exposed.Version != Supported ||
                exposed.Manifest?.ScheduledForDeletion != false) return null;
            var assembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => !a.IsDynamic &&
                a.GetName().Name == "AutoDuty" && a.GetName().Version == Supported &&
                pi.GetPlugin(a) is { IsLoaded: true } live && ReferenceEquals(live.Manifest, exposed.Manifest));
            if (assembly == null) return null;
            var host = assembly.GetType("AutoDuty.AutoDuty", true)!;
            var main = assembly.GetType("AutoDuty.Configurations.ConfigurationMain", true)!;
            var overrides = assembly.GetType("AutoDuty.Helpers.ConfigOverrideHelper", true)!;
            var repair = assembly.GetType("AutoDuty.Configurations.RepairLoopActionConfig", true)!;
            // Unlike GetCurrentProfile, ActiveProfile never selects another profile as a side effect.
            if (Shared(host, "Plugin") is not { } plugin || Property(plugin, "Stage")?.ToString() != "Stopped" ||
                Shared(overrides, "HasOverrides") is not false || Shared(main, "Instance") is not { } root ||
                new DutyActivity(assembly, pi, (_, _) => { }).Read(default) != DutyActivity.State.Idle) return null;
            var commons = AssemblyLoadContext.GetLoadContext(assembly)?.Assemblies.SingleOrDefault(a => a.GetName().Name == "ECommons");
            if (commons?.GetType("ECommons.Configuration.EzConfig") is not { } ez ||
                !ReferenceEquals(Shared(ez, "Config"), root)) return null;
            var save = main.GetMethod("Save", Static, Type.EmptyTypes);
            return save?.ReturnType == typeof(void) ? Locate(root, repair, save.CreateDelegate<Action>()) : null;
        }
        catch (Exception) { return null; }
    }

    internal string? Identity() => Bind()?.Identity;
    internal bool? Read(string plugin, string key) => plugin == "AutoDuty" && key == "Repair" ? Bind()?.Read() : null;
    internal bool CanChange(string plugin, string key) => plugin == "AutoDuty" && key == "Repair" && Bind() != null;

    internal void Set(string plugin, string key, bool enabled, string expectedIdentity)
    {
        if (plugin != "AutoDuty" || key != "Repair") throw new InvalidOperationException("不支持的跑本设置。");
        Change(Bind, enabled, expectedIdentity);
    }

    private static void Change(Func<Repair?> bind, bool enabled, string expectedIdentity)
    {
        if (bind() is not { } item || item.Identity != expectedIdentity)
            throw new InvalidOperationException("请停止跑本，核对原配置和轮次间修理选项。");
        var before = item.Read();
        if (before == enabled) return;
        bool Current() => bind() is { } live && live.Identity == expectedIdentity && ReferenceEquals(live.Target, item.Target);
        try
        {
            item.Write(enabled);
            item.Save();
            if (!Current() || item.Read() != enabled)
                throw new InvalidOperationException("未能核实轮次间自动修理设置。");
        }
        catch
        {
            if (Current() && item.Read() == enabled)
            {
                item.Write(before);
                item.Save();
            }
            throw;
        }
    }
}
