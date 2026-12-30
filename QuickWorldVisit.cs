using System.Reflection;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using Lumina.Excel.Sheets;

namespace LocalToolkit;

internal sealed partial class NavigationManager
{
    internal QuickWorldVisit? WorldVisit { get; set; }
    internal Assembly? VisitProvider => realmConflict ? null : realmPlugin;
    internal string? VisitNotice(bool panel = false) => panel
        ? PluginNotice.PanelMissing(pi, PluginNeed.Realm) : PluginNotice.Missing(pi, PluginNeed.Realm);
}

internal sealed partial class QuickWorldVisit : IDisposable
{
    private const string Command = "/agworld";
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IPlayerState player;
    private readonly IObjectTable objects;
    private readonly ICondition flags;
    private readonly IChatGui chat;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly ToolboxPreferences prefs;
    private readonly NavigationManager navigation;
    private readonly IGameGui gui;
    private readonly WorldVisitMenu menu;
    private readonly VisitWorld[] worlds;
    private readonly ICallGateSubscriber<uint, uint, float, Dictionary<string,object>, Task> path;
    private readonly ICallGateSubscriber<bool> mine;
    private readonly ICallGateSubscriber<Task> stop;
    private readonly ICallGateSubscriber<string> routeStatus;
    private readonly NavigationChannel pathGate, mineGate, stopGate, statusGate;
    private readonly bool registered;
    private bool disposed, atHub, started, submitted;
    private uint source;
    private ulong character;
    private (uint Id, uint Territory) hub;
    private VisitWorld target;
    private Task? route;
    private Task? partyStop;
    private bool mayTeleport;
    private long stopDeadline;
    private GroundLeg? ground;
    private readonly Wayfinder.AetheryteTravel crystals;
    private Wayfinder.AetheryteQuote? transfer;
    private Assembly? provider;
    private long next, deadline, stable, requested;
    private VisitInputStamp visitInputs;
    private string lastTrace = "";
    private string status = "";
    internal bool Active => target.Id != 0 || journey != Trip.None;
    internal bool Registered => registered;

    internal QuickWorldVisit(IDalamudPluginInterface pi, NavigationManager navigation, IFramework framework,
        ICommandManager commands, IChatGui chat, ToolboxPreferences prefs, ICondition flags, IClientState client,
        IPlayerState player, IObjectTable objects, IDataManager data, IGameGui gui, ISeStringEvaluator evaluator, IPluginLog log,
        IPartyList party)
    {
        this.navigation = navigation;
        this.framework = framework;
        this.commands = commands;
        this.chat = chat;
        this.prefs = prefs;
        this.flags = flags;
        this.client = client;
        this.player = player;
        this.objects = objects;
        this.gui = gui;
        this.data = data;
        toDesk = pi.GetIpcSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task>("MappingTheRealm.PathToArea");
        deskGate = new(toDesk);
        crystals = new(data, objects, client, flags, gui, party);
        this.log = log;
        worlds = WorldVisitCatalog.Build(data.GetExcelSheet<World>());
        menu = new(gui, objects, player, client, flags, data, evaluator, worlds.Select(w => w.Name).ToHashSet(StringComparer.Ordinal));
        path = pi.GetIpcSubscriber<uint, uint, float, Dictionary<string, object>, Task>("MappingTheRealm.PathToInteractableById");
        mine = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathingForCaller");
        stop = pi.GetIpcSubscriber<Task>("MappingTheRealm.StopAsync");
        routeStatus = pi.GetIpcSubscriber<string>("MappingTheRealm.GetNavigationStatus");
        statusGate = new(routeStatus);
        pathGate = new(path);
        mineGate = new(mine);
        stopGate = new(stop);
        registered = commands.AddHandler(Command, new CommandInfo(Handle)
        {
            AllowedInMacros = true, HelpMessage = "打开轨道转移的跨服页。输入服务器全名、home 回原服、stop 停止。"
        });
        travelRegistered = commands.AddHandler(TravelCommand, new CommandInfo(HandleTravel)
        {
            AllowedInMacros = true, HelpMessage = "轨道转移。inn 回旅馆，tp 水晶名或编号，world 服务器名，home 回原服，flag 前往旗标，stop 停止。"
        });
        framework.Update += Tick;
        if (prefs.Current.WorldVisitDiagnostics)
            log.Information("[快速跨服] 国服候选 {Count}，/agworld 已注册 {Active}。仅按用户指令启动。", worlds.Length, registered);
    }

    private void Handle(string _, string text)
    {
        if (disposed) return;
        var value = text.Trim();
        if (value.Length == 0) { page = Page.World; commands.ProcessCommand("/windowfix world"); return; }
        if (value.Equals("stop", StringComparison.OrdinalIgnoreCase) || value == "停止") { Cancel(); return; }
        Request(value);
    }

    private void Request(string value)
    {
        if (disposed) return;
        if (navigation.Flag?.Busy == true) { chat.Print("[机灵] 请先停止前往旗标，再发起跨服。"); return; }
        if (Active) { chat.Print("[机灵] 已有旅行正在进行，请先停止。"); return; }
        if (!client.IsLoggedIn || player.ContentId == 0) { End("等待角色登录。"); return; }
        var destination = WorldVisitCatalog.Resolve(worlds, value, player.HomeWorld.RowId);
        if (destination.Id == 0) { End("没有匹配的国服服务器，请输入全名。"); return; }
        source = player.CurrentWorld.RowId;
        if (source == destination.Id) { End($"已经在{destination.Name}。"); return; }
        if (source == 0 || !worlds.Any(w => w.Id == source)) { End("无法核实当前服务器。"); return; }
        character = player.ContentId;
        target = destination;
        hub = WorldVisitCatalog.Hub(prefs.Current.WorldVisitHub, client.TerritoryType);
        visitInputs = prefs.ManualActions?.VisitInputs ?? default;
        requested = Environment.TickCount64;
        deadline = requested + 480_000;
        stable = next = 0;
        Stage($"准备前往{destination.Label}，使用{HubLabel(hub.Id)}大水晶。");
    }

    private void Stage(string text)
    {
        if (text == status) return;
        status = text;
        if (prefs.Current.WorldVisitDiagnostics)
            log.Information("[快速跨服] {Source} → {Destination}，{Detail}", source, target.Id, text);
    }

    private static readonly InputId[] movement = [InputId.MOVE_FORE, InputId.MOVE_BACK, InputId.MOVE_LEFT,
        InputId.MOVE_RIGHT, InputId.MOVE_STRIFE_L, InputId.MOVE_STRIFE_R, InputId.MOVE_AND_STEER,
        InputId.AUTORUN_KEY, InputId.AUTORUN_PAD, InputId.ESC, InputId.PAD_CANCEL, InputId.JUMP];

    internal static unsafe string? Manual(bool loading, bool confirming = false)
    {
        var input = UIInputData.Instance();
        if (input == null) return loading ? null : "未能核实输入状态";
        foreach (var key in movement) if (input->IsInputIdDownIgnoreGamepadModifier(key)) return $"移动或取消键 {key}";
        const MouseButtonFlags both = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        if (confirming &&
            ((input->CursorInputs.MouseButtonHeldFlags & both) != 0 ||
            input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_OK))) return "手动点击或确认";
        ref var pad = ref input->GamepadInputs;
        return (input->CursorInputs.MouseButtonHeldFlags & both) == both || pad.LeftStickLeft > .15f ||
            pad.LeftStickRight > .15f || pad.LeftStickUp > .15f || pad.LeftStickDown > .15f ||
            !loading && FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.IsAutoRunning() ? "手动移动或自动跑步" : null;
    }

    private void Tick(IFramework f)
    {
        if (disposed || f.IsFrameworkUnloading) return;
        try
        {
            var now = Environment.TickCount64;
            if (Active) Update(now);
            else if (refreshQuotes && now >= refreshAt) RefreshQuotes(now);
        }
        catch (Exception ex)
        {
            log.Warning("[快速跨服] {Reason}", DiagnosticPrivacy.Error(ex));
            if (Active) End("无法核实旅行状态，已停止，未重复提交。");
            else { refreshQuotes = false; listOwner = 0; available = homes = []; refreshAt = Environment.TickCount64 + 10000; }
        }
    }

    private void Update(long now)
    {
        var loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType == 0 || objects.LocalPlayer == null;
        if (flags[ConditionFlag.LoggingOut] || (!loading && !client.IsLoggedIn) ||
            player.ContentId != 0 && player.ContentId != character)
        { End("角色状态变化，已停止。"); return; }
        if (loading && transfer != null) sawLoading = true;
        var manual = Manual(loading, started && !submitted && !menu.Submitted);
        var actions = prefs.ManualActions;
        if (manual == null && actions != null && actions.VisitInputs != visitInputs && !submitted && !menu.Submitted)
        {
            // Check both ownership and the active step. A manual teleport while
            // walking, or a replacement MTR instance, cannot inherit this exception.
            var current = actions.VisitInputs;
            var owns = current.Overrides == visitInputs.Overrides && route is { IsCompleted: false } &&
                provider != null && provider == navigation.VisitProvider && Owns();
            var stage = owns && statusGate.Matches(provider!) && statusGate.Handler is Func<string>
                ? routeStatus.InvokeFunc() : null;
            if (current.Interrupts(visitInputs, owns, stage))
                manual = current.Overrides != visitInputs.Overrides ? "本次行程中收到新的手动技能输入"
                    : "未能核实传送候选属于本次 MTR 传送步骤";
            else if (prefs.Current.WorldVisitDiagnostics)
                log.Information("[快速跨服] 本插件所属 MTR 行程中收到传送候选，保留路线，等待实际换区。");
            visitInputs = current;
        }
        if (manual != null)
        {
            if (prefs.Current.WorldVisitDiagnostics) log.Information("[快速跨服] 让出原因 {Reason}，上一步 {Stage}", manual, status);
            Cancel();
            return;
        }
        if (now >= deadline) { End(submitted ? "游戏仍可能在排队，请查看原生跨界窗口。" : "行程超时，未重试。"); return; }
        if (mayTeleport && route is { IsCompleted: false } && crystals.InParty)
        {
            if (provider == null || provider != navigation.VisitProvider || !stopGate.Matches(provider) || !Owns())
            { End("无法核实原跨服路线归属，未重新规划。"); return; }
            mayTeleport = false;
            partyStop = stop.InvokeFunc();
            Observe(partyStop);
            stopDeadline = now + 30_000;
            Stage("已组队，正在撤销原路线，随后改用个人交通。");
            return;
        }
        if (partyStop != null && now >= stopDeadline) { End("等待原路线结束超时，未请求传送。"); return; }
        if (now < next) return;
        next = now + 150;
        if (loading || player.ContentId == 0)
        {
            if (deskVisit == null && doorInstance == 0 && route == null && transfer == null && !submitted && !menu.Submitted && !menu.DailyPending)
            { End("正在换区，请稍后再试。"); return; }
            stable = 0;
            return;
        }
        if (deskVisit != null && player.CurrentWorld.RowId == source &&
            client.TerritoryType == destinationRoom.Id)
        { End($"已进入{destinationRoom.Name}。"); return; }
        if (deskVisit != null && (flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
            flags[ConditionFlag.OccupiedInCutSceneEvent])) return;
        if (client.IsPvP || flags[ConditionFlag.InCombat] || flags[ConditionFlag.Unconscious] ||
            flags[ConditionFlag.BoundByDuty] || flags[ConditionFlag.BoundByDuty56] || flags[ConditionFlag.BoundByDuty95] ||
            flags[ConditionFlag.RidingPillion] || flags[ConditionFlag.OperatingSiegeMachine] ||
            flags[ConditionFlag.Crafting] || flags[ConditionFlag.Gathering] || flags[ConditionFlag.TradeOpen] ||
            flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78])
        { End("当前处于战斗、副本、剧情或受限状态。"); return; }
        if (!submitted && !menu.Submitted && !menu.DailyPending && player.CurrentWorld.RowId != source)
        { End("当前服务器已变化，停止之前的请求。"); return; }
        if (partyStop != null)
        {
            if (!partyStop.IsCompleted || route is not { IsCompleted: true }) return;
            if (!partyStop.IsCompletedSuccessfully || provider == null || provider != navigation.VisitProvider)
            { End("停止结果或导航插件已变化，未重新规划。"); return; }
            if (flags[ConditionFlag.Casting] || flags[ConditionFlag.Occupied] || crystals.ConfirmPending) return;
            partyStop = route = null;
            provider = null;
            requested = now;
        }
        if (journey != Trip.None) { ContinueTravel(now); return; }
        if (transfer is { } direct)
        {
            if (now - requested >= 90_000) { End("等待直达大水晶超时，未重复传送。"); return; }
            if (client.TerritoryType == direct.Origin) return;
            if (client.TerritoryType != hub.Territory) { End("未到达所选大水晶区域。"); return; }
            if (flags[ConditionFlag.Casting] || flags[ConditionFlag.Occupied] || crystals.ConfirmPending) return;
            transfer = null;
            requested = now;
        }
        if (started)
        {
            var result = menu.Poll(now);
            if (prefs.Current.WorldVisitDiagnostics && lastTrace != menu.Trace)
            {
                lastTrace = menu.Trace;
                log.Information("[快速跨服] 目标 {World}，{Details}", target.Id, lastTrace);
            }
            if (result == WorldVisitMenuState.Blocked) { End(menu.Status); return; }
            if (result == WorldVisitMenuState.Complete)
            {
                End(player.CurrentWorld.RowId == target.Id && player.ContentId == character
                    ? $"已确认抵达{target.Name}。" : "未能核实目标服务器，已停止。");
                return;
            }
            if (!submitted && (menu.Submitted || result == WorldVisitMenuState.Submitted))
            { submitted = true; deadline = now + 1_800_000; }
            Stage(menu.Status);
            return;
        }
        if (ground != null)
        {
            if (client.TerritoryType != hub.Territory || objects.LocalPlayer is not { } local ||
                flags[ConditionFlag.Mounted] || flags[ConditionFlag.InFlight] || flags[ConditionFlag.Diving] || flags[ConditionFlag.Casting] ||
                flags[ConditionFlag.OccupiedInEvent] || flags[ConditionFlag.WatchingCutscene])
            { End("同城步行状态已变化。"); return; }
            if (menu.InRange(hub.Id))
            {
                ground.Release();
                ground = null;
                atHub = true;
                stable = now;
                Stage("已到大水晶附近，等待地面移动结束。");
                return;
            }
            var result = ground.Poll(now, local.Position);
            if (result == GroundState.Stopped) End(ground.Status);
            else if (result == GroundState.UseRealm)
            {
                ground.Release();
                ground = null;
                if (navigation.Poll(true).Yield) End("其他导航正在工作，未接管。");
                else Launch();
            }
            else Stage(ground.Status);
            return;
        }
        var snapshot = navigation.Poll(true);
        if (route != null)
        {
            if (!route.IsCompleted)
            {
                if (provider != navigation.VisitProvider || !Owns() || snapshot.Navex.Yield || snapshot.Vnav.Yield)
                    End("其他导航接管或路线已停止。");
                return;
            }
            if (!route.IsCompletedSuccessfully)
            { End(route.IsCanceled ? "MTR 行程被取消。" : "MTR 未能到达大水晶，未重复传送。"); return; }
            route = null;
            provider = null;
            atHub = true;
            stable = now;
            Stage("已结束寻路，正在核对大水晶。");
            return;
        }
        if (atHub && now - stable < 950) return;
        if (snapshot.Yield) { End("其他导航正在工作或状态不明，未接管。"); return; }
        if (!atHub && actions?.Holding == true)
        {
            if (now - requested > 5000) End("先前的手动操作仍未结束，未请求传送。");
            else Stage("等待先前的手动技能结束。");
            return;
        }
        if (flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.OccupiedInCutSceneEvent] ||
            flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] || flags[ConditionFlag.Mounting] ||
            flags[ConditionFlag.Mounting71] || flags[ConditionFlag.MountOrOrnamentTransition] || gui.GameUiHidden ||
            !gui.GetAddonByName("SelectYesno").IsNull && gui.GetAddonByName("SelectYesno").IsVisible)
        { End("请先结束当前读条、过场或交互。"); return; }
        if (client.TerritoryType == hub.Territory && menu.InRange(hub.Id) &&
            !flags[ConditionFlag.Mounted] && !flags[ConditionFlag.InFlight] && !flags[ConditionFlag.Diving])
        {
            if (!menu.Begin(hub.Id, target.Id, now)) { End(menu.Status); return; }
            started = true;
            deadline = now + 45_000;
            Stage(menu.Status);
            return;
        }
        if (atHub)
        {
            if (now - stable > 5000) End("抵达后未找到范围内可交互的大水晶，请手动靠近。");
            return;
        }
        if (now - requested > 5000) { End("跨服准备超时，请重新启动。"); return; }
        var canWalk = !flags[ConditionFlag.Mounted] && !flags[ConditionFlag.InFlight] && !flags[ConditionFlag.Diving];
        if (client.TerritoryType == hub.Territory && canWalk && objects.LocalPlayer is { } actor &&
            menu.TryHub(hub.Id, out var crystal) &&
            snapshot.LocalTravel(Vector3.Distance(actor.Position, crystal), CanTravel(navigation.VisitProvider)) != NavigationEngine.Realm &&
            (snapshot.CanSubmit(NavigationEngine.Navex) || snapshot.CanSubmit(NavigationEngine.Vnav) ||
             snapshot.WaitForGround(false, false)))
        {
            ground = new(navigation, crystal, null);
            Stage("已核实本区大水晶，准备步行。");
            return;
        }
        if (client.TerritoryType != hub.Territory && canWalk && navigation.VisitProvider == null &&
            snapshot.Select(NavigationMode.PreferRealm) is NavigationEngine.Navex or NavigationEngine.Vnav)
        {
            if (crystals.InParty) { End("组队时不发起大水晶传送，其他跨区路线需要 MappingTheRealm。"); return; }
            var fare = prefs.Current.FlagFare;
            var quote = FlagRoute.Direct(crystals.Read(), hub.Territory, default, fare, hub.Id);
            if (quote == null) { End("没有符合费用设置的直达大水晶，其他跨区路线需要 MappingTheRealm。"); return; }
            if (!crystals.TryTeleport(quote, fare == FlagRoute.FreeOnly ? 0 : quote.Cost, out var reason))
            { End(reason); return; }
            transfer = quote;
            visitInputs = actions?.VisitInputs ?? visitInputs;
            Stage(reason);
            return;
        }
        Launch();
    }

    private bool CanTravel(Assembly? p) =>
        p != null && pathGate.Matches(p) && mineGate.Matches(p) && stopGate.Matches(p) &&
        mineGate.Handler is Func<bool> && stopGate.Handler is Func<Task> &&
        pathGate.Handler?.Method.GetParameters() is { Length: 4 } args &&
        args[3].ParameterType.FullName == "MappingTheRealm.Ipc.MovementOptions" &&
        FlagRoute.Compatible(p, args[3].ParameterType);

    private void Launch()
    {
        var p = navigation.VisitProvider;
        if (!CanTravel(p))
        {
            var reason = navigation.VisitNotice() ?? "MappingTheRealm 的寻路接口未就绪，请检查版本及加载状态。";
            End($"{reason}也可自行走到所选大水晶旁，下马后重试。");
            return;
        }
        provider = p;
        // The same-city shortcut was formerly a walk. Never turn it into
        // an unrequested paid teleport, even when the provider allows one.
        var trip = client.TerritoryType == hub.Territory
            ? FlagRoute.Options(FlagRoute.FreeOnly, FlagRoute.Inherit, true)
            : FlagRoute.Options(prefs.Current.FlagFare, FlagRoute.Inherit, false);
        trip["LandAndDismount"] = true;
        mayTeleport = FlagRoute.ConfigureTeleport(trip, crystals.InParty);
        route = path.InvokeFunc(hub.Territory, hub.Id, 0f, trip);
        Observe(route);
        Stage($"MTR 正在前往{HubLabel(hub.Id)}大水晶，目的服为{target.Name}。");
    }

    private bool Owns() => provider != null && mineGate.Matches(provider) && mine.InvokeFunc();

    private static void Observe(Task task) => _ = task.ContinueWith(static t => _ = t.Exception,
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void Cancel()
    {
        if (!Active) return;
        End(submitted || menu.Submitted ? "停止等待，游戏可能仍会完成跨界，请在原生窗口管理排队。" :
            transfer != null ? "停止观察，已提交的传送仍可能完成。" : "已让出操作，停止本次旅行。");
    }

    private void End(string reason)
    {
        try
        {
            ground?.Release();
            if (partyStop == null && route is { IsCompleted: false } && provider != null && stopGate.Matches(provider) && Owns())
                Observe(stop.InvokeFunc());
        }
        catch (Exception ex) { log.Warning("[快速跨服] 未尝试全局停止。{Reason}", DiagnosticPrivacy.Error(ex)); }
        Stage(reason);
        ground = null;
        route = partyStop = null;
        mayTeleport = false;
        provider = null;
        menu.Reset();
        lastTrace = "";
        target = default;
        journey = Trip.None;
        destinationRoom = default;
        company = default;
        doorInstance = 0;
        companyRest = doorAt = 0;
        barracks = doorConfirmed = false;
        deskVisit = null;
        chosenCrystal = null;
        sawLoading = false;
        refreshAt = 0;
        transfer = null;
        started = atHub = submitted = false;
        if (!disposed) chat.Print($"[机灵] {reason}");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        framework.Update -= Tick;
        if (registered) commands.RemoveHandler(Command);
        if (travelRegistered) commands.RemoveHandler(TravelCommand);
        if (Active) Cancel();
    }
}
