using System.Numerics;
using System.Reflection;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace LocalToolkit;

internal sealed partial class NavigationManager
{
    internal FlagTravel? Flag { get; set; }
}

internal sealed partial class FlagTravel : IDisposable
{
    private const string Command = "/agflag";
    private readonly IDalamudPluginInterface pi;
    private readonly NavigationManager navigation;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IPlayerState player;
    private readonly IObjectTable objects;
    private readonly ICondition flags;
    private readonly IChatGui chat;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly ToolboxPreferences prefs;
    private readonly IDataManager data;
    private readonly ICallGateSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task> path;
    private readonly ICallGateSubscriber<Task> stop;
    private readonly ICallGateSubscriber<bool> mine;
    private readonly NavigationChannel pathGate, mineGate, stopGate;
    private Assembly? provider;
    private WeakReference<Delegate>? submittedEndpoint;
    private Task? route, stopping;
    private GroundLeg? ground;
    private readonly Wayfinder.AetheryteTravel crystals;
    private Wayfinder.AetheryteQuote? transfer;
    private ulong character;
    private uint world, territory, map;
    private Vector2 target;
    private int fare;
    private long deadline, next;
    private bool disposed, cancel;
    private bool mayTeleport, rerouting;
    internal bool Busy { get; private set; }
    internal bool Registered { get; }
    internal string Status { get; private set; } = "在地图上插旗后点击前往，再次点击或手动移动可停止。";

    internal FlagTravel(IDalamudPluginInterface pi, NavigationManager navigation, IFramework framework,
        IClientState client, IPlayerState player, IObjectTable objects, ICondition flags, IChatGui chat,
        ICommandManager commands, IPluginLog log, ToolboxPreferences prefs, IDataManager data, IGameGui gui, IPartyList party)
    {
        this.pi = pi;
        this.navigation = navigation;
        this.framework = framework;
        this.client = client;
        this.player = player;
        this.objects = objects;
        this.flags = flags;
        this.chat = chat;
        this.commands = commands;
        this.log = log;
        this.prefs = prefs;
        this.data = data;
        crystals = new(data, objects, client, flags, gui, party);
        path = pi.GetIpcSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task>("MappingTheRealm.PathToArea");
        mine = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathingForCaller");
        stop = pi.GetIpcSubscriber<Task>("MappingTheRealm.StopAsync");
        pathGate = new(path);
        mineGate = new(mine);
        stopGate = new(stop);
        Registered = commands.AddHandler(Command, new CommandInfo(Handle)
        {
            AllowedInMacros = true,
            HelpMessage = "按「统一寻路管理」的坐骑和费用策略前往地图旗标。再次执行或手动移动停止，/agflag stop 只停止。"
        });
        framework.Update += Tick;
        var config = prefs.Current;
        var method = pathGate.Handler?.Method;
        log.Information("[前往旗标] /agflag 已注册 {Registered}，费用 {Fare}，坐骑 {Mount}，MTR 选项接口 {Compatible}。",
            Registered, FlagRoute.FareName(config.FlagFare), config.FlagMount,
            method != null && FlagRoute.Accepts(method.Module.Assembly, method));
    }

    private void Handle(string _, string args)
    {
        if (disposed) return;
        var text = args.Trim();
        if (text.Length == 0) Toggle();
        else if (text.Equals("stop", StringComparison.OrdinalIgnoreCase) || text == "停止") cancel = Busy;
        else chat.Print("[机灵] /agflag 切换前往旗标，/agflag stop 只停止。");
    }

    internal void Toggle()
    {
        if (disposed) return;
        if (Busy) { cancel = true; return; }
        if (saveIssue != null) { chat.Print($"[机灵] {saveIssue}"); return; }
        Busy = true;
        Status = "准备核对旗标和导航状态。";
        deadline = Environment.TickCount64 + 5_000;
    }

    internal static bool Valid(uint territory, uint map, float x, float z) =>
        territory is > 0 and < ushort.MaxValue && map is > 0 and < ushort.MaxValue &&
        MathF.Abs(x) < 10_000 && MathF.Abs(z) < 10_000;

    internal static bool Arrived(uint expected, uint actual, Vector2 target, Vector3 position) =>
        expected != 0 && expected == actual && Vector2.DistanceSquared(target, new(position.X, position.Z)) <= 25f;

    internal static bool CanCancel(bool pending, bool sameProvider, bool mine) => pending && sameProvider && mine;

    private void Tick(IFramework f)
    {
        if (!Busy || disposed || f.IsFrameworkUnloading) return;
        try { Update(Environment.TickCount64); }
        catch (Exception ex)
        {
            log.Warning("[前往旗标] {Reason}", DiagnosticPrivacy.Error(ex));
            End("无法核实旗标或导航状态，未重复提交。");
        }
    }

    private void Update(long now)
    {
        if (stopping != null && !rerouting)
        {
            if (stopping.IsCompleted && route is { IsCompleted: true })
                Finish(stopping.IsCompletedSuccessfully ? "已停止前往旗标。" : "行程已结束，停止请求未能确认。");
            else if (now >= deadline) Finish("未收到停止回执，请检查 MTR 行程。");
            return;
        }
        if (cancel) { End("手动停止前往旗标。"); return; }
        if (navigation.WorldVisit?.Active == true) { End("请先停止跨服行程。"); return; }
        if (now >= deadline) { End("前往旗标超时，未重试。"); return; }
        var local = objects.LocalPlayer;
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType == 0 || local == null;
        if (QuickWorldVisit.Manual(loading) is { } reason) { End($"已让出操作，{reason}。"); return; }
        if (flags[ConditionFlag.LoggingOut] || !loading && !client.IsLoggedIn ||
            (route != null || ground != null || transfer != null) && player.ContentId != 0 && player.ContentId != character)
        { End("角色状态已变化。"); return; }
        if (mayTeleport && route is { IsCompleted: false } && crystals.InParty)
        {
            if (!SameProvider() || !mine.InvokeFunc()) { Finish("行程归属已变化，未重新规划。"); return; }
            mayTeleport = false;
            rerouting = true;
            stopping = stop.InvokeFunc();
            Observe(stopping);
            deadline = now + 30_000;
            Status = "已组队，正在撤销原路线，随后改用个人交通。";
            return;
        }
        if (now < next) return;
        next = now + 200;
        if (loading || local == null || player.ContentId == 0 || player.CurrentWorld.RowId == 0)
        {
            if (route == null && transfer == null) End("请等待登录或换区完成。");
            else Status = "正在换区，等待原行程继续。";
            return;
        }
        if ((route != null || ground != null || transfer != null) && world != player.CurrentWorld.RowId) { End("服务器已变化。"); return; }
        if (client.IsPvP || flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
            flags[ConditionFlag.Crafting] || flags[ConditionFlag.Gathering] || flags[ConditionFlag.TradeOpen])
        { End("处于战斗、副本或其他受限状态。"); return; }
        if (rerouting)
        {
            if (stopping is not { IsCompleted: true } || route is not { IsCompleted: true }) return;
            if (!stopping.IsCompletedSuccessfully || !SameProvider() || !OriginalFlag())
            { Finish("停止结果、导航插件或原旗标已变化，未重新规划。"); return; }
            if (flags[ConditionFlag.Casting] || flags[ConditionFlag.Occupied] || crystals.ConfirmPending) return;
            route = stopping = null;
            provider = null;
            submittedEndpoint = null;
            rerouting = false;
            Launch(local.Position);
            return;
        }
        if (transfer is { } waiting)
        {
            if (client.TerritoryType == waiting.Origin) return;
            if (client.TerritoryType != territory || CurrentMap() != map || !OriginalFlag())
            { End("换区后旗标或地图层级已变化，未继续。"); return; }
            if (flags[ConditionFlag.Casting] || flags[ConditionFlag.Occupied] || crystals.ConfirmPending) return;
            transfer = null;
            deadline = now + 900_000;
            ground = new(navigation, null, target);
        }
        if (ground != null)
        {
            if (territory != client.TerritoryType || map != CurrentMap() ||
                flags[ConditionFlag.InFlight] || flags[ConditionFlag.Diving] || flags[ConditionFlag.Casting] || flags[ConditionFlag.OccupiedInEvent] ||
                flags[ConditionFlag.WatchingCutscene] || !OriginalFlag())
            { End("旗标、区域或角色状态已变化。"); return; }
            if (Arrived(territory, client.TerritoryType, target, local.Position))
            { End("已抵达旗标附近。"); return; }
            var result = ground.Poll(now, local.Position);
            if (result == GroundState.Stopped) End(ground.Status);
            else if (result == GroundState.UseRealm)
            {
                ground.Release();
                ground = null;
                Launch(local.Position, groundChecked: true);
            }
            else Status = ground.Status;
            return;
        }
        if (route == null) { Launch(local.Position); return; }
        if (!route.IsCompleted)
        {
            var state = navigation.Poll();
            if (!SameProvider() || !mine.InvokeFunc())
            {
                if (!route.IsCompleted) Finish("导航已切换或原行程已结束，未请求停止。");
                return;
            }
            if (state.Navex.Yield || state.Vnav.Yield) { End("其他导航接管。"); return; }
            var stage = territory == client.TerritoryType ? "正在前往旗标" : "正在跨区前往旗标";
            Status = $"{stage} · {FlagRoute.FareName(fare)}";
            return;
        }
        if (!route.IsCompletedSuccessfully)
        {
            if (route.Exception is { } fault)
            {
                var code = fault.GetBaseException().Data["MappingTheRealm.Code"] as string;
                log.Warning("[前往旗标] MTR 行程失败 {Code} {Reason}", code ?? "未知", DiagnosticPrivacy.Error(fault));
            }
            End(route.IsCanceled ? "MTR 行程已取消。" :
                fare == FlagRoute.FreeOnly ? "未能按「不许付款」抵达旗标，未改用付费路线。" :
                "MTR 未能完成行程，请核对路线和交通条件。未重试。");
            return;
        }
        var pos = local.Position;
        log.Information("[前往旗标] 路线完成，实际区域 {Territory}，平面距离 {Distance:F1} 米。",
            client.TerritoryType, Vector2.Distance(target, new(pos.X, pos.Z)));
        End(!Arrived(territory, client.TerritoryType, target, pos) ? "路线结束，尚未抵达旗标附近，未重试。" :
            CurrentMap() != map ? "已到旗标平面坐标附近，请核对地图层级。" : "已抵达旗标附近。");
    }

    private static unsafe uint CurrentMap()
    {
        var agent = AgentMap.Instance();
        return agent == null ? 0u : agent->CurrentMapId;
    }

    // Take the current setting, not a saved (possibly stale) profile. A user
    // selecting a particular mount still gets MTR's mount-aware travel.
    private static bool PreferWalking(Assembly provider, int mount, float distance)
    {
        if (distance <= 35f) return true;
        try
        {
            var kind = provider.GetType("MappingTheRealm.Navigation.Settings.WorldTravelSettings");
            var model = provider.GetType("MappingTheRealm.Navigation.Settings.WorldTravelConfig")
                ?.GetProperty("Settings")?.GetValue(null);
            if (model == null || kind == null || model.GetType() != kind) return false;
            return mount == FlagRoute.Inherit && kind.GetField("UseMount")?.GetValue(model) is false ||
                kind.GetField("MinMountDistance")?.GetValue(model) is uint minimum && distance < minimum;
        }
        catch (Exception) { return false; }
    }

    private unsafe bool OriginalFlag()
    {
        var agent = AgentMap.Instance();
        if (agent == null || agent->FlagMarkerCount == 0) return false;
        var pin = agent->FlagMapMarkers[0];
        return pin.TerritoryId == territory && pin.MapId == map && target == new Vector2(pin.XFloat, pin.YFloat);
    }

    private unsafe void Launch(Vector3 position, bool groundChecked = false)
    {
        if (flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.OccupiedInCutSceneEvent] ||
            flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || flags[ConditionFlag.Mounting] ||
            flags[ConditionFlag.Mounting71] || flags[ConditionFlag.MountOrOrnamentTransition] ||
            flags[ConditionFlag.RidingPillion] || flags[ConditionFlag.OperatingSiegeMachine])
        { End("请先结束当前读条、过场或交互。"); return; }
        var agent = AgentMap.Instance();
        if (agent == null || agent->FlagMarkerCount == 0) { End("请先在地图上插旗。"); return; }
        var pin = agent->FlagMapMarkers[0];
        if (!Valid(pin.TerritoryId, pin.MapId, pin.XFloat, pin.YFloat)) { End("旗标无效，请重新插旗。"); return; }
        territory = pin.TerritoryId;
        map = pin.MapId;
        var sameZone = territory == client.TerritoryType;
        if (data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory) is not { } zone)
        { End("无法核对旗标所在区域，请重新插旗。"); return; }
        if (FlagRoute.NeedsWard(sameZone, zone.TerritoryIntendedUse.RowId))
        { End("住宅区旗标没有小区编号，请先进入目标小区。"); return; }
        // The flag stores world X/Z. MTR resolves terrain height in the destination zone.
        target = new(pin.XFloat, pin.YFloat);
        if (map == CurrentMap() && Arrived(territory, client.TerritoryType, target, position))
        { End("已经在旗标附近。"); return; }
        var snapshot = navigation.Poll(true);
        if (snapshot.Yield) { End("其他导航正在工作或状态不明，未接管。"); return; }
        var realm = navigation.VisitProvider;
        var compatible = realm != null && pathGate.Handler is { } gate && FlagRoute.Accepts(realm, gate.Method) &&
            pathGate.Matches(realm) && mineGate.Matches(realm) && stopGate.Matches(realm) &&
            mineGate.Handler is Func<bool> && stopGate.Handler is Func<Task>;
        var distance = Vector2.Distance(target, new(position.X, position.Z));
        var surface = !flags[ConditionFlag.InFlight] && !flags[ConditionFlag.Diving];
        var mounted = flags[ConditionFlag.Mounted];
        var ride = zone.Mount && compatible && !PreferWalking(realm!, prefs.Current.FlagMount, distance);
        if (!groundChecked && sameZone && map == CurrentMap() && surface && (!mounted || !compatible) &&
            snapshot.LocalTravel(distance, compatible, ride) != NavigationEngine.Realm &&
            (snapshot.CanSubmit(NavigationEngine.Navex) || snapshot.CanSubmit(NavigationEngine.Vnav) ||
             snapshot.WaitForGround(false, false)))
        {
            character = player.ContentId;
            world = player.CurrentWorld.RowId;
            deadline = Environment.TickCount64 + 900_000;
            ground = new(navigation, null, target);
            Status = "核对旗标地面位置。";
            return;
        }
        if (!sameZone && realm == null && surface && !mounted && zone.Map.RowId == map &&
            snapshot.Select(NavigationMode.PreferRealm) is NavigationEngine.Navex or NavigationEngine.Vnav)
        {
            if (crystals.InParty) { End("组队时不发起大水晶传送，其他跨区交通需要 MappingTheRealm。"); return; }
            fare = prefs.Current.FlagFare;
            var direct = FlagRoute.Direct(crystals.Read(), territory, target, fare);
            if (direct == null) { End("没有符合费用设置的直达大水晶，其他跨区交通需要 MappingTheRealm。"); return; }
            character = player.ContentId;
            world = player.CurrentWorld.RowId;
            if (!crystals.TryTeleport(direct, fare == FlagRoute.FreeOnly ? 0 : direct.Cost, out var reason))
            { End(reason); return; }
            transfer = direct;
            deadline = Environment.TickCount64 + 90_000;
            Status = reason;
            chat.Print($"[机灵] {reason}");
            return;
        }
        if (PluginNotice.Missing(pi, PluginNeed.Realm) is { } notice) { End(notice); return; }
        provider = navigation.VisitProvider;
        if (provider == null || pathGate.Handler is not { } endpoint || !FlagRoute.Accepts(provider, endpoint.Method))
        { End("MappingTheRealm 的坐骑和费用接口未就绪，请检查版本及加载状态。未发起行程。"); return; }
        submittedEndpoint = new(endpoint);
        var config = prefs.Current;
        fare = config.FlagFare;
        var preferred = config.FlagMount;
        var mount = FlagRoute.ResolveMount(preferred, preferred > 0 && Unlocked((uint)preferred) &&
            data.GetExcelSheet<Lumina.Excel.Sheets.Mount>().GetRowOrDefault((uint)preferred) != null);
        var options = FlagRoute.Options(fare, mount, sameZone);
        if (!SameProvider()) { End("前往旗标需要兼容的 MappingTheRealm。"); return; }
        mayTeleport = FlagRoute.ConfigureTeleport(options, crystals.InParty);
        character = player.ContentId;
        world = player.CurrentWorld.RowId;
        route = path.InvokeFunc(territory, FlagRoute.Center(target), FlagRoute.Radius, false, options);
        Observe(route);
        deadline = Environment.TickCount64 + 900_000;
        var fallback = preferred == mount ? "" : "指定坐骑不可用，本次随机。";
        var charge = fare == FlagRoute.FreeOnly ? "" : "可能消耗金币。";
        Status = $"前往旗标 · {FlagRoute.FareName(fare)}。{fallback}{charge}手动移动或再次点击可停止。";
        log.Information("[前往旗标] 已提交一次 MTR 行程，区域 {From} → {To}，地图 {Map}，费用 {Fare}，坐骑 {Mount}。",
            client.TerritoryType, territory, map, FlagRoute.FareName(fare), mount);
        chat.Print($"[机灵] {Status}");
    }

    // The channel survives a reload. Only the exact binding which accepted this route may be stopped.
    private bool SameProvider() => submittedEndpoint != null && submittedEndpoint.TryGetTarget(out var endpoint) &&
        ReferenceEquals(endpoint, pathGate.Handler) && provider != null && provider == navigation.VisitProvider &&
        pi.GetPlugin(provider) is { IsLoaded: true, InternalName: "MappingTheRealm" } &&
        pathGate.Matches(provider) && mineGate.Matches(provider) && stopGate.Matches(provider) &&
        mineGate.Handler is Func<bool> && stopGate.Handler is Func<Task>;

    private static void Observe(Task task) => _ = task.ContinueWith(static t => _ = t.Exception,
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void End(string reason)
    {
        if (ground != null)
        {
            try { ground.Release(); }
            catch (Exception ex) { log.Warning("[前往旗标] 地面导航释放失败 {Reason}", DiagnosticPrivacy.Error(ex)); }
            ground = null;
        }
        if (route is { IsCompleted: false } && stopping == null)
        {
            try
            {
                var same = SameProvider();
                var owned = same && mine.InvokeFunc();
                if (CanCancel(!route.IsCompleted, same, owned))
                {
                    stopping = stop.InvokeFunc();
                    Observe(stopping);
                    deadline = Environment.TickCount64 + 10_000;
                    Status = "正在停止前往旗标。";
                    log.Information("[前往旗标] 已请求停止所属行程，原因 {Reason}", reason);
                    if (!disposed) return;
                }
                else log.Information("[前往旗标] 原行程不再归属当前实例，未调用停止。");
            }
            catch (Exception ex)
            {
                log.Warning("[前往旗标] 停止请求失败 {Reason}", DiagnosticPrivacy.Error(ex));
                reason = "停止请求失败，请检查 MTR 行程。";
            }
        }
        Finish(reason);
    }

    private void Finish(string reason)
    {
        Busy = cancel = false;
        mayTeleport = rerouting = false;
        route = stopping = null;
        transfer = null;
        provider = null;
        submittedEndpoint = null;
        next = 0;
        Status = reason;
        log.Information("[前往旗标] {Reason}", reason);
        if (!disposed) chat.Print($"[机灵] {reason}");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        framework.Update -= Tick;
        if (Registered) commands.RemoveHandler(Command);
        if (Busy) End("插件卸载，结束前往旗标。");
    }
}
