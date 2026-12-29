using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit;

internal readonly record struct NavigationBinding(NavigationEngine Engine, Assembly Provider, INavigationDriver Driver)
{
    internal string Name => Engine == NavigationEngine.Realm ? "MappingTheRealm" : "vnavmesh";
}

// All external state reads happen on the framework thread. The UI only sees published snapshots.
internal sealed partial class NavigationManager : IDisposable
{
    private sealed record View(NavigationSnapshot Engines);
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ToolboxPreferences preferences;
    private readonly RealmNavigation realm;
    private readonly VnavNavigation vnav;
    private readonly NavexNavigation navex;
    private Assembly? realmPlugin, vnavPlugin, navexPlugin;
    private bool realmConflict, vnavConflict, navexConflict;
    private int dirty = 1;
    private long nextScan, nextPoll, nextWarning, nextBlockCheck;
    private DateTime sampled;
    private volatile View current = new(default);
    private volatile string? lastEvent;
    private volatile string? approachBlock;
    private long panelUntil;
    private NavigationSnapshot? reported;
    private long nextReport;
    private bool disposed;

    internal NavigationManager(IDalamudPluginInterface pi, IFramework framework, IClientState client,
        ToolboxPreferences preferences, IPluginLog log)
    {
        this.pi = pi;
        this.framework = framework;
        this.log = log;
        this.preferences = preferences;
        realm = new(pi) { Territory = () => client.TerritoryType };
        vnav = new(pi);
        navex = new(pi);
        pi.ActivePluginsChanged += PluginsChanged;
        framework.Update += Update;
    }

    internal NavigationMode Mode => (NavigationMode)preferences.Current.ApproachNavigationMode;
    internal NavigationSnapshot Snapshot => current.Engines;
    internal void Report(string message) => lastEvent = message;

    internal bool NeedsBlockReason()
    {
        var now = Environment.TickCount64;
        if (now < nextBlockCheck || now >= Volatile.Read(ref panelUntil)) return false;
        nextBlockCheck = now + 250;
        return true;
    }

    internal void UpdateBlockReason(string? reason) => approachBlock = reason;

    private void PluginsChanged(IActivePluginsChangedEventArgs _) => Interlocked.Exchange(ref dirty, 1);

    private void Update(IFramework _)
    {
        var now = Environment.TickCount64;
        if (now < nextPoll && Volatile.Read(ref dirty) == 0) return;
        nextPoll = now + 200;
        var status = Poll();
        if (status != reported && now >= nextReport)
        {
            nextReport = now + 15_000;
            reported = status;
            log.Information("[统一寻路] MTR {Mtr}，vnavmesh {Vnav}，Navex {Navex}。短途引擎 {Provider}。",
                Describe(status.Realm), Describe(status.Vnav), Describe(status.Navex), status.Select(Mode));
        }
    }

    private void Scan()
    {
        realmPlugin = vnavPlugin = navexPlugin = null;
        realmConflict = vnavConflict = navexConflict = false;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.IsDynamic) continue;
            var name = a.GetName().Name;
            if (name is not ("MappingTheRealm" or "vnavmesh" or "Navex") ||
                pi.GetPlugin(a) is not { IsLoaded: true } plugin || plugin.InternalName != name) continue;
            switch (name)
            {
                case "MappingTheRealm": realmConflict |= realmPlugin != null; realmPlugin = a; break;
                case "vnavmesh": vnavConflict |= vnavPlugin != null; vnavPlugin = a; break;
                case "Navex": navexConflict |= navexPlugin != null; navexPlugin = a; break;
            }
        }

        // A plugin can be announced before its entry assembly becomes visible.
        foreach (var plugin in pi.InstalledPlugins)
        {
            if (!plugin.IsLoaded) continue;
            switch (plugin.InternalName)
            {
                case "MappingTheRealm": realmConflict |= realmPlugin == null; break;
                case "vnavmesh": vnavConflict |= vnavPlugin == null; break;
                case "Navex": navexConflict |= navexPlugin == null; break;
            }
        }
    }

    internal NavigationSnapshot Poll(bool force = false)
    {
        if (disposed || !framework.IsInFrameworkUpdateThread) return Snapshot;
        var frame = framework.LastUpdateUTC;
        if (!force && frame != default && sampled == frame && Volatile.Read(ref dirty) == 0) return Snapshot;
        sampled = frame;
        var now = Environment.TickCount64;
        NavigationSnapshot state;
        var unknown = new NavigationStatus(NavigationState.Unknown, "等待插件实例");
        try
        {
            if (Interlocked.Exchange(ref dirty, 0) != 0 || now >= nextScan)
            {
                Scan();
                nextScan = now + (realmConflict || vnavConflict || navexConflict ? 1_000 : 15_000);
            }
            state = new(realmConflict ? unknown : realm.Read(realmPlugin),
                vnavConflict ? unknown : vnav.Read(vnavPlugin),
                navexConflict ? unknown : navex.Read(navexPlugin));
        }
        catch (Exception ex)
        {
            state = new(unknown, unknown, unknown);
            if (now >= nextWarning)
            {
                nextWarning = now + 10_000;
                log.Warning("[统一寻路] 暂时让出移动控制。{Error}", DiagnosticPrivacy.Error(ex));
            }
        }
        if (state != Snapshot) current = new(state);
        return state;
    }

    internal bool IsCurrent(NavigationBinding binding) =>
        pi.GetPlugin(binding.Provider) is { IsLoaded: true } plugin &&
        (binding.Engine == NavigationEngine.Realm && plugin.InternalName == "MappingTheRealm" && realmPlugin == binding.Provider ||
         binding.Engine == NavigationEngine.Vnav && plugin.InternalName == "vnavmesh" && vnavPlugin == binding.Provider);

    internal NavigationBinding? Acquire()
    {
        if (disposed || !framework.IsInFrameworkUpdateThread) return null;
        var engine = Poll(force: true).Select(Mode);
        NavigationBinding? binding = engine switch
        {
            NavigationEngine.Realm when realmPlugin != null => new(engine, realmPlugin, realm),
            NavigationEngine.Vnav when vnavPlugin != null => new(engine, vnavPlugin, vnav),
            _ => null,
        };
        return binding is { } value && IsCurrent(value) ? value : null;
    }

    internal (int Running, int Waypoints) Sample()
    {
        var state = Poll();
        if (state.Realm.State == NavigationState.Moving || state.Navex.State == NavigationState.Moving) return (1, -1);
        if (state.Vnav.State == NavigationState.Moving && vnavPlugin != null)
            return (1, vnav.Count(vnavPlugin));
        if (state.Realm.State == NavigationState.Unknown || state.Vnav.State == NavigationState.Unknown ||
            state.Navex.State == NavigationState.Unknown || state is { Realm.State: NavigationState.Missing,
            Vnav.State: NavigationState.Missing, Navex.State: NavigationState.Missing }) return (-1, -1);
        return (0, 0);
    }

    public void Dispose()
    {
        disposed = true;
        framework.Update -= Update;
        pi.ActivePluginsChanged -= PluginsChanged;
    }
}
