using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Plugin;

namespace LocalToolkit.WinMan;

// Invoked on the framework thread. Only Daily owns its settings, module lifecycle and persistence.
// The caller journals the old value and polls both the runtime and the saved config after acceptance.
internal sealed class DailyFeatureAccess(IDalamudPluginInterface pi)
{
    private const string Plugin = "DailyRoutines";
    private static bool Supported(Version? version) =>
        version is { Major: 2, Minor: 3, Build: 3, Revision: 1 } or { Major: 2, Minor: 3, Build: 4, Revision: 2 };
    private static readonly ConditionalWeakTable<Assembly, Contract> Contracts = new();
    internal static void ClearCache() => Contracts.Clear();
    private WeakReference<Assembly>? daily;

    internal static string? StorageKey(string key) =>
        key is "SkipLogo" or "PreventAFK" ? key : OverlapSnapshot.DailyKey(key);

    // Keep only weak references across plugin reloads. Never instantiate a second plugin or config.
    private Contract? Find()
    {
        bool Active(Assembly assembly) =>
            pi.GetPlugin(assembly) is { InternalName: Plugin, IsLoaded: true, IsDev: false } owner &&
            Supported(owner.Version) && owner.Version == assembly.GetName().Version;
        if (daily == null || !daily.TryGetTarget(out var assembly) || !Active(assembly))
        {
            assembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a =>
                !a.IsDynamic && a.GetName() is { Name: Plugin } n && Supported(n.Version) && Active(a));
            if (assembly == null) return null;
            daily = new(assembly);
        }
        return Contracts.GetValue(assembly, a => new Contract(a));
    }

    private sealed class Contract(Assembly assembly)
    {
        private static readonly BindingFlags Static = BindingFlags.Static | BindingFlags.Public;
        private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly Type config = assembly.GetType("DailyRoutines.Internal.IPluginConfig")
            ?? assembly.GetType("DailyRoutines.Internal.PluginConfig", true)!;
        private readonly Type manager = assembly.GetType("DailyRoutines.Manager.ModuleManager", true)!;
        private readonly Type names = assembly.GetType("DailyRoutines.Module.ModuleIDs", true)!;

        internal object? Config() => config.GetMethod("Instance", Static, Type.EmptyTypes)?.Invoke(null, null);
        internal object? Manager() => manager.BaseType?.GetMethod("InstanceNullable", Static, Type.EmptyTypes)?.Invoke(null, null);
        internal bool Known(string key, string id) => key == id ||
            names.GetField(key, Static) is { IsLiteral: true } field && field.GetRawConstantValue() is string value && value == id;

        internal static bool Ready(object owner) =>
            owner.GetType().GetProperty("IsBusy")?.GetValue(owner) is false &&
            owner.GetType().GetProperty("IsTemporaryModuleTestActive")?.GetValue(owner) is false &&
            owner.GetType().GetProperty("IsChangingTemporaryModuleState")?.GetValue(owner) is false;

        internal static bool Standalone(object owner, string name, bool enabled)
        {
            var module = owner.GetType().GetMethod("GetModuleByName", [typeof(string)])?.Invoke(owner, [name]);
            if (module == null || module.GetType().GetProperty("IsEnabled")?.GetValue(module) is not bool on || on != enabled)
                return false;
            // Check both directions up front. Do not offer to disable a module that would
            // need another setting changed to restore it later.
            bool Empty(string key) => module.GetType().GetProperty(key)?.GetValue(module) is ICollection { Count: 0 };
            return Empty("PairModules") && Empty("PrecedingModules") && Empty("ConflictModules");
        }

        internal static bool CanSave(object obj, string key) =>
            key is "SkipLogo" or "PreventAFK" &&
            obj.GetType().GetProperty(key) is { GetMethod.IsPublic: true, SetMethod.IsPublic: true, PropertyType: var type } &&
            type == typeof(bool) && obj.GetType().GetMethod("Save", Instance, Type.EmptyTypes)?.ReturnType == typeof(void);

        internal static void SaveSetting(object obj, string key, bool value)
        {
            if (!CanSave(obj, key)) throw new InvalidOperationException();
            var property = obj.GetType().GetProperty(key)!;
            var save = obj.GetType().GetMethod("Save", Instance, Type.EmptyTypes)!;
            var old = (bool)property.GetValue(obj)!;
            if (old == value) throw new InvalidOperationException();
            try
            {
                property.SetValue(obj, value);
                save.Invoke(obj, null);
                if (!Equals(property.GetValue(obj), value)) throw new InvalidOperationException("Daily 设置未生效。");
            }
            catch
            {
                if (Equals(property.GetValue(obj), value))
                {
                    property.SetValue(obj, old);
                    save.Invoke(obj, null);
                }
                throw;
            }
        }
    }

    private sealed record State(object Config, string? Name, bool Enabled, bool Writable);

    private State? Inspect(string key, bool checkWrite)
    {
        if (StorageKey(key) is not { } id || Find() is not { } api || api.Config() is not { } config ||
            api.Manager() is not { } owner || !Contract.Ready(owner)) return null;
        if (key is "SkipLogo" or "PreventAFK")
        {
            if (config.GetType().GetProperty(key)?.GetValue(config) is not bool value) return null;
            return new(config, null, value, checkWrite && Contract.CanSave(config, key));
        }
        if (!api.Known(key, id) ||
            config.GetType().GetProperty("ModuleEnabled")?.GetValue(config) is not Dictionary<string, bool> configured ||
            !configured.TryGetValue(id, out var wanted)) return null;
        var query = pi.GetIpcSubscriber<string, bool?>("DailyRoutines.IsModuleEnabled");
        if (!query.HasFunction) return null;
        // Ask by name first, then try Daily's own ID only if the name was unknown.
        // Never treat a missing IPC result, a pending transition or an override as "off".
        var name = key;
        var active = query.InvokeFunc(name);
        if (active == null && key != id) active = query.InvokeFunc(name = id);
        if (active != wanted) return null;
        var canChange = checkWrite &&
            pi.GetIpcSubscriber<string, bool, bool>("DailyRoutines.LoadModule").HasFunction &&
            pi.GetIpcSubscriber<string, bool, bool, bool>("DailyRoutines.UnloadModule").HasFunction &&
            Contract.Standalone(owner, name, wanted);
        return new(config, name, wanted, canChange);
    }

    // Read the running sub-option. A missing module file can still mean "enabled".
    // No changes to the module or its other healing options are made by this probe.
    internal string RaiseStatus()
    {
        const string name = "HealerHelper", id = "m_85105220";
        const string unknown = "Daily 的复活重定向状态未知。";
        try
        {
            if (Find() is not { } api) return "Daily 未加载或版本未适配。";
            if (!api.Known(name, id) || api.Manager() is not { } manager || !Contract.Ready(manager) ||
                manager.GetType().Module.ModuleVersionId != new Guid("7785b2cb-0d58-4ebf-8cd3-07e192af540f")) return unknown;
            var query = pi.GetIpcSubscriber<string, bool?>("DailyRoutines.IsModuleEnabled");
            if (!query.HasFunction) return unknown;
            var active = query.InvokeFunc(name) ?? query.InvokeFunc(id);
            if (active == false) return "Daily 治疗职业技能优化未启用。";
            var get = manager.GetType().GetMethod("GetModuleByName", [typeof(string)]);
            var module = get?.Invoke(manager, [name]) ?? get?.Invoke(manager, [id]);
            if (active != true || module == null ||
                module.GetType().Module.ModuleVersionId != new Guid("b70c01cd-3eeb-440b-af07-ef7aa20f861c")) return unknown;
            return ReadEasyRaise(module) switch
            {
                true => "Daily 的复活重定向已开启。建议仅关闭「治疗职业技能优化」中的复活子项。",
                false => "Daily 的复活重定向已关闭，治疗模块仍开启。",
                _ => unknown,
            };
        }
        catch (Exception) { return unknown; }
    }

    private static bool? ReadEasyRaise(object module)
    {
        var fields = module.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var config = fields.SingleOrDefault(f => f.FieldType.GetField("EasyRaise") != null)?.GetValue(module);
        var item = config?.GetType().GetField("EasyRaise")?.GetValue(config);
        return item?.GetType().GetField("Enabled")?.GetValue(item) as bool?;
    }

    internal bool? Read(string key)
    {
        try { return Inspect(key, false)?.Enabled; }
        catch { return null; }
    }

    internal bool CanChange(string key)
    {
        try { return Inspect(key, true)?.Writable == true; }
        catch { return false; }
    }

    internal void Set(string key, bool enabled)
    {
        if (Inspect(key, true) is not { Writable: true } state || state.Enabled == enabled)
            throw new InvalidOperationException("Daily 模块或配置已变化，请重新检查。");
        if (state.Name == null)
        {
            Contract.SaveSetting(state.Config, key, enabled);
            return;
        }
        bool accepted = enabled
            ? pi.GetIpcSubscriber<string, bool, bool>("DailyRoutines.LoadModule").InvokeFunc(state.Name, true)
            : pi.GetIpcSubscriber<string, bool, bool, bool>("DailyRoutines.UnloadModule").InvokeFunc(state.Name, true, false);
        if (!accepted) throw new InvalidOperationException("Daily 未受理模块切换，请在原插件核对。");
    }
}
