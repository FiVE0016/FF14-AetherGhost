using System.Diagnostics;
using System.Reflection;
using Dalamud.Plugin;

namespace LocalToolkit;

// Only the live Daily stance module may identify a submission as automatic.
// A shared OmenTools helper or a BMR queue hook can also run for a player press.
internal static class StanceSource
{
    private const string Plugin = "DailyRoutines", Name = "AutoTankStance", Id = "m_92fd8079";

    private sealed record Lookup(WeakReference<Assembly> Owner, WeakReference<object> Module, long Until);
    private static Lookup? recent;

    internal static bool FromDaily(IDalamudPluginInterface pi)
    {
        try
        {
            var type = Resolve(pi, Environment.TickCount64);
            if (type == null) return false;
            var stack = new StackTrace(false);
            for (int i = 0; i < stack.FrameCount; ++i)
                for (var caller = stack.GetFrame(i)?.GetMethod()?.DeclaringType; caller != null; caller = caller.DeclaringType)
                    if (caller == type) return true;
        }
        catch (Exception) { Volatile.Write(ref recent, null); }
        return false;
    }

    private static Type? Resolve(IDalamudPluginInterface pi, long now)
    {
        bool Live(Assembly assembly) =>
            pi.GetPlugin(assembly) is { IsLoaded: true, InternalName: Plugin };

        // Cache only the short-lived discovery result, never a positive stack
        // match. Recheck the active instance and enable flags even on a hit.
        var cache = Volatile.Read(ref recent);
        var hit = cache != null && now < cache.Until;
        var assembly = hit && cache!.Owner.TryGetTarget(out var owner) && Live(owner)
            ? owner
            : AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a =>
                !a.IsDynamic && a.GetName().Name == Plugin && Live(a));
        if (assembly?.GetType("DailyRoutines.Module.ModuleIDs")?.GetField(Name)?.GetRawConstantValue() is not Id)
            return null;

        var managerType = assembly.GetType("DailyRoutines.Manager.ModuleManager");
        var manager = managerType?.BaseType?.GetMethod("InstanceNullable", Type.EmptyTypes)?.Invoke(null, null);
        if (manager == null || managerType!.GetProperty("IsBusy")?.GetValue(manager) is not false ||
            managerType.GetProperty("IsTemporaryModuleTestActive")?.GetValue(manager) is not false ||
            managerType.GetProperty("IsChangingTemporaryModuleState")?.GetValue(manager) is not false)
            return null;

        var get = managerType.GetMethod("GetModuleByName", [typeof(string)]);
        var module = get?.Invoke(manager, [Id]);
        if (!hit || !cache!.Module.TryGetTarget(out var previous) || !ReferenceEquals(previous, module))
        {
            var byName = get?.Invoke(manager, [Name]);
            if (module != null && byName != null && !ReferenceEquals(module, byName)) return null;
            module ??= byName;
            if (module == null) return null;
            Volatile.Write(ref recent, new Lookup(new(assembly), new(module), now + 200));
        }
        var type = module!.GetType();
        return type.Assembly.GetName().Name == "DailyRoutines.Modules" &&
            type.GetProperty("IsInitialized")?.GetValue(module) is true &&
            type.GetProperty("IsEnabled")?.GetValue(module) is true ? type : null;
    }
}
