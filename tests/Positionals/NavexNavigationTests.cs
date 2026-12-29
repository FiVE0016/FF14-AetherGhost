using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

// Inert fixtures from the actual Navex DLL. Never initialize the plugin, submit paths or call a movement IPC.
internal static class NavexNavigationTests
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    internal static void Run(Assembly navex, Assembly toolkit, Action<bool, string> check)
    {
        var adapter = toolkit.GetType("LocalToolkit.NavexNavigation", true)!;
        var observe = adapter.GetMethod("Observe", BindingFlags.Static | BindingFlags.NonPublic)!;
        object Blank(string name) => RuntimeHelpers.GetUninitializedObject(navex.GetType("Navex." + name, true)!);
        static FieldInfo Field(object holder, string name) => holder.GetType().GetField(name, Members)!;
        static void Set(object holder, string name, object? value) => Field(holder, name).SetValue(holder, value);
        static void Link(object holder, object obj) => holder.GetType().GetFields(Members)
            .Single(f => f.FieldType == obj.GetType()).SetValue(holder, obj);

        void Expect(object status, string expected, string why)
        {
            object? Read(string member) => status.GetType().GetProperty(member, Members)!.GetValue(status);
            check(Read("State")?.ToString() == expected && Read("Own") is false && Read("CanRoute") is false,
                $"Navex {why}: expected {expected}, got {status}");
        }

        var adapterShell = RuntimeHelpers.GetUninitializedObject(adapter);
        Expect(adapter.GetMethod("Read", Members)!.Invoke(adapterShell, [null])!, "Missing", "not loaded");
        Expect(observe.Invoke(null, [navex, null])!, "Unknown", "unregistered channel");
        Expect(observe.Invoke(null, [navex, (Func<ulong>)(() => 1UL)])!, "Unknown", "foreign provider");

        var executor = Blank("Runtime.NavigationMoveExecutor");
        var loader = Blank("Runtime.NavDataLoader");
        var store = Blank("Runtime.NavDataStore");
        var service = Blank("Runtime.NavigationService");
        Link(loader, store);
        Link(executor, store);
        var queries = (IDictionary)Activator.CreateInstance(Field(service, "activeQueries").FieldType)!;
        Set(service, "sessionLock", Activator.CreateInstance(Field(service, "sessionLock").FieldType));
        Set(service, "activeQueries", queries);
        Set(loader, "groundProgress", -1f);
        Set(loader, "flightProgress", -1f);

        Func<ulong> Owner(object move)
        {
            var ipc = Blank("Integration.PluginIPC");
            Link(ipc, move);
            Link(ipc, service);
            Link(ipc, loader);
            return ipc.GetType().GetMethods(Members).First(m => m.ReturnType == typeof(ulong) &&
                m.GetParameters().Length == 0 && m.Name.StartsWith("<Start>", StringComparison.Ordinal))
                .CreateDelegate<Func<ulong>>(ipc);
        }
        var source = Owner(executor);
        Expect(observe.Invoke(null, [toolkit, source])!, "Unknown", "stale provider");
        void Test(string expected, string why) => Expect(observe.Invoke(null, [navex, source])!, expected, why);
        Test("Loading", "missing ground mesh");
        Set(loader, "groundProgress", 0.5f);
        Test("Loading", "building mesh");
        Set(loader, "groundProgress", -1f);
        var data = RuntimeHelpers.GetUninitializedObject(Field(store, "current").FieldType);
        var ground = data.GetType().GetProperty("Ground")!.PropertyType;
        Link(data, RuntimeHelpers.GetUninitializedObject(ground));
        Set(store, "current", data);
        Test("Idle", "ground ready");
        Set(loader, "isFlightSupported", true);
        Test("Idle", "flight pending but ground ready");
        queries.Add(1L, null);
        Test("Calculating", "another plugin planning before execution");
        queries.Clear();
        var path = RuntimeHelpers.GetUninitializedObject(Field(executor, "activePath").FieldType);
        var pending = typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(path.GetType()).Invoke(null, [path]);
        Set(executor, "pendingPlanTask", pending);
        Test("Calculating", "pending managed move");
        Set(executor, "pendingPlanTask", null);
        Set(executor, "activePath", path);
        Test("Moving", "direct path without a plan ID");
        Set(executor, "isPaused", true);
        Test("Paused", "paused direct path");
        var second = Blank("Runtime.NavigationMoveExecutor");
        Link(second, store);
        source = Owner(second);
        Test("Idle", "new provider must not reuse old movement state");
    }
}
