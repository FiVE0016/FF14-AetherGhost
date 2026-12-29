using System.Reflection;
using Dalamud.Plugin;

namespace LocalToolkit.WinMan;

// Resolve the current provider on each framework-thread request. Do not hold a
// plugin instance, config or delegate across a reload or a character switch.
internal sealed class NavigationFeatureAccess(IDalamudPluginInterface pi)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Travel = "MappingTheRealm.Navigation.Settings.WorldTravelConfig";

    private static bool Supports(string plugin, string key, Version? version) => plugin switch
    {
        "Navex" => version == new Version(1, 0, 4, 0) && key is "EnableDTR" or "ShowWaypoints",
        "vnavmesh" => version == new Version(0, 9, 5, 0) && key is "EnableDTR" or "ShowWaypoints",
        "MappingTheRealm" => version == new Version(2, 0, 0, 0) && key == "UseSprint",
        _ => false,
    };

    private static object? Instance(IExposedPlugin exposed)
    {
        var api = typeof(IDalamudPluginInterface).Assembly;
        if (exposed.GetType() != api.GetType("Dalamud.Plugin.ExposedPlugin")) return null;
        var local = api.GetType("Dalamud.Plugin.Internal.Types.LocalPlugin", true)!;
        var record = exposed.GetType().GetFields(Private).Single(f => f.FieldType == local).GetValue(exposed);
        return record?.GetType() == local ? local.GetField("instance", Private)?.GetValue(record) : null;
    }

    private sealed record Switch(Func<bool> Read, Action<bool>? Set);

    private Switch? Bind(string plugin, string key)
    {
        try
        {
            var exposed = pi.InstalledPlugins.SingleOrDefault(p => p.InternalName == plugin);
            if (exposed is not { IsLoaded: true, IsDev: false } || !Supports(plugin, key, exposed.Version) ||
                exposed.Manifest?.ScheduledForDeletion != false || Instance(exposed) is not { } instance) return null;
            var type = instance.GetType();
            var assembly = type.Assembly;
            var identity = assembly.GetName();
            if (identity.Name != plugin || identity.Version != exposed.Version ||
                pi.GetPlugin(assembly) is not { IsLoaded: true } live ||
                !ReferenceEquals(exposed.Manifest, live.Manifest)) return null;

            if (plugin == "MappingTheRealm")
            {
                // Character-scoped settings can replace the global defaults; the
                // native saver may silently refuse writes to an unreadable profile.
                if (type.FullName != "MappingTheRealm.Navigation.Plugin") return null;
                var model = assembly.GetType(Travel)?.GetProperty("Settings")?.GetValue(null);
                if (model == null) return null;
                var field = assembly.GetType("MappingTheRealm.Navigation.Settings.WorldTravelSettings")?.GetField(key);
                return field?.FieldType == typeof(bool) ? new(() => (bool)field.GetValue(model)!, null) : null;
            }

            if (type.FullName != plugin + ".Plugin" ||
                type.GetField("serviceProvider", Private)?.GetValue(instance) is not IServiceProvider provider) return null;
            var navex = plugin == "Navex";
            var storeType = assembly.GetType(navex ? "Navex.Hosting.PluginConfigStore" : "vnavmesh.Internal.PluginConfig", true)!;
            var store = provider.GetService(storeType);
            if (store?.GetType() != storeType) return null;
            var config = navex ? storeType.GetProperty("Current")?.GetValue(store) : store;
            if (config == null || (navex && config.GetType() != assembly.GetType("Navex.Hosting.PluginConfig"))) return null;
            var save = storeType.GetMethod("Save", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            if (save?.ReturnType != typeof(void)) return null;
            return BindSetting(config, key, save.CreateDelegate<Action>(store));
        }
        catch (Exception) { return null; }
    }

    private static Switch? BindSetting(object config, string key, Action save)
    {
        if (key is not ("EnableDTR" or "ShowWaypoints")) return null;
        var type = config.GetType();
        Func<bool> read;
        Action<bool> write;
        if (type.GetProperty(key) is { GetMethod.IsPublic: true, SetMethod.IsPublic: true } property &&
            property.PropertyType == typeof(bool) && !property.GetMethod.IsStatic && !property.SetMethod.IsStatic)
        {
            read = property.GetMethod.CreateDelegate<Func<bool>>(config);
            write = property.SetMethod.CreateDelegate<Action<bool>>(config);
        }
        else if (type.GetField(key) is { IsStatic: false, IsInitOnly: false } field && field.FieldType == typeof(bool))
        {
            read = () => (bool)field.GetValue(config)!;
            write = value => field.SetValue(config, value);
        }
        else return null;

        return new(read, desired =>
        {
            var before = read();
            if (before == desired) return;
            try
            {
                write(desired);
                save();
                if (read() != desired) throw new InvalidOperationException("寻路插件未接受本次修改。");
            }
            catch
            {
                // Save may have persisted the new value before notifying listeners.
                if (read() == desired) write(before);
                save();
                throw;
            }
        });
    }

    internal bool? Read(string plugin, string key)
    {
        try { return Bind(plugin, key)?.Read(); }
        catch (Exception) { return null; }
    }

    internal bool CanChange(string plugin, string key) => Bind(plugin, key)?.Set != null;

    internal void Set(string plugin, string key, bool enabled)
    {
        var update = Bind(plugin, key)?.Set ?? throw new InvalidOperationException("寻路插件已变化或不支持直接修改此项。");
        update(enabled);
        if (Read(plugin, key) != enabled) throw new InvalidOperationException("未能核实寻路插件设置，请在原插件检查。");
    }
}
