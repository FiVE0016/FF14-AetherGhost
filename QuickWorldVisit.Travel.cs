using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using PlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;
using Lumina.Excel.Sheets;
using Quote = Wayfinder.AetheryteQuote;

namespace LocalToolkit;

internal sealed partial class QuickWorldVisit
{
    private const string TravelCommand = "/agtravel";
    private readonly IDataManager data;
    private readonly ICallGateSubscriber<uint, Vector3, float, bool, Dictionary<string, object>, Task> toDesk;
    private readonly NavigationChannel deskGate;
    private readonly bool travelRegistered;
    private enum Trip { None, Inn, Crystal, Company }
    private Trip journey;
    private InnRoom[]? rooms;
    private InnRoom destinationRoom;
    private string argument = "";
    private Quote? chosenCrystal;
    private bool sawLoading;
    private Quote[] available = [], homes = [];
    private static Wayfinder.Residence Kind(Quote q) =>
        Wayfinder.AetheryteTravel.HouseKind(q.Id, q.SubIndex, q.Territory);
    private Dictionary<uint, string> areas = [], regions = [];
    private string region = "";
    private string[] regionNames = [];
    private ulong listOwner;
    private uint listWorld, listZone;
    private bool refreshQuotes;
    private long refreshAt;

    private void HandleTravel(string _, string text)
    {
        if (disposed) return;
        var parts = text.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
        var arg = parts.Length > 1 ? parts[1] : "";
        switch (parts[0].ToLowerInvariant())
        {
            case "stop" or "停止" when arg.Length == 0:
                if (Active) Cancel();
                else if (navigation.Flag is { Busy: true } flag) flag.Toggle();
                return;
            case "world" or "跨服" when arg.Length != 0: Request(arg); return;
            case "home" or "回原服" when arg.Length == 0: Request("home"); return;
            case "inn" or "回旅馆": BeginTravel(Trip.Inn, arg); return;
            case "tp" or "传送" when arg.Length != 0: BeginTravel(Trip.Crystal, arg); return;
            case "flag" or "旗标" when arg.Length == 0:
                if (Active) chat.Print("[机灵] 请先停止当前旅行。");
                else if (navigation.Flag == null) chat.Print("[机灵] 前往旗标未就绪。");
                else if (!navigation.Flag.Busy) navigation.Flag.Toggle();
                return;
            case "world" or "跨服": page = Page.World; break;
            case "" or "tp" or "传送": page = Page.Crystals; break;
            default:
                chat.Print("[机灵] /agtravel 可用参数有 tp 水晶名或编号、inn 旅馆名、world 服务器名、home、flag、stop。");
                return;
        }
        commands.ProcessCommand("/windowfix world");
    }

    private void BeginTravel(Trip type, string value = "", Quote? quote = null)
    {
        if (disposed) return;
        if (Active || navigation.Flag?.Busy == true) { chat.Print("[机灵] 请先停止当前旅行。"); return; }
        if (!client.IsLoggedIn || player.ContentId == 0 || player.CurrentWorld.RowId == 0 ||
            client.TerritoryType == 0 || objects.LocalPlayer is not { IsDead: false })
        { End("请等待角色和当前地图就绪。"); return; }
        if (navigation.VisitProvider == null && type == Trip.Inn && navigation.VisitNotice() is { } issue)
        { End(issue); return; }
        source = player.CurrentWorld.RowId;
        character = player.ContentId;
        journey = type;
        chosenCrystal = quote;
        argument = value;
        visitInputs = prefs.ManualActions?.VisitInputs ?? default;
        requested = Environment.TickCount64;
        stable = 0;
        next = requested + 100;
        deadline = requested + (type is Trip.Inn or Trip.Company ? 900_000 : 90_000);
        Stage(type == Trip.Company ? "正在核对军团目的地与路线。" : type == Trip.Crystal ? "正在复核水晶报价和组队状态。" : "正在核对旅馆与路线。");
    }

    private bool CurrentList => client.IsLoggedIn && listOwner != 0 && player.ContentId == listOwner &&
        player.CurrentWorld.RowId == listWorld && listZone == client.TerritoryType &&
        !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51];

    // Refresh the game's teleport list on the framework thread. The panel
    // holds only copied values. Submitting always obtains a second quote.
    private void RefreshQuotes(long now)
    {
        refreshQuotes = false;
        refreshAt = now + 8000;
        listOwner = 0;
        available = homes = [];
        if (!client.IsLoggedIn || player.ContentId == 0 || flags[ConditionFlag.InCombat] ||
            objects.LocalPlayer is not { IsDead: false, IsCasting: false }) return;
        var all = crystals.ReadList(true);
        homes = all.Where(q => Kind(q) != Wayfinder.Residence.None).ToArray();
        available = all.Where(q => Kind(q) == Wayfinder.Residence.None).ToArray();
        var sheet = data.GetExcelSheet<TerritoryType>();
        areas = available.Select(q => (uint)q.Territory).Distinct().ToDictionary(id => id,
            id => sheet.GetRowOrDefault(id)?.PlaceName.ValueNullable?.Name.ToString() ?? "");
        regions = areas.Keys.ToDictionary(id => id, id => TravelCatalog.Region(sheet.GetRowOrDefault(id)));
        regionNames = regions.Values.Distinct().OrderBy(x => x, Comparer<string>.Create(PinyinOrder.Compare)).ToArray();
        if (!regionNames.Contains(region)) region = "";
        listZone = client.TerritoryType;
        listWorld = player.CurrentWorld.RowId;
        listOwner = player.ContentId;
        if (available.Length == 0 && homes.Length == 0) refreshAt = now + 3000;
    }

    private InnRoom[] Inns => rooms ??= TravelCatalog.Rooms(data.GetExcelSheet<Warp>(), data.GetExcelSheet<Aetheryte>());

    private void ContinueTravel(long now)
    {
        if (journey == Trip.Company) { ContinueCompany(now); return; }
        if (transfer is { } direct)
        {
            if (flags[ConditionFlag.Casting] || flags[ConditionFlag.Occupied] || crystals.ConfirmPending) return;
            if (TravelCatalog.Arrived(direct.Origin, direct.Territory, client.TerritoryType, sawLoading))
                End($"已抵达{direct.Name}所在区域。");
            else if (client.TerritoryType != direct.Origin || sawLoading)
                End("传送落点与所选区域不符，未重试。");
            else if (now - requested > 15000) End("未观察到传送完成，未重复提交。");
            return;
        }

        var snapshot = navigation.Poll(true);
        if (deskVisit != null)
        {
            if (snapshot.Yield) { deskVisit.Resting = 0; return; }
            PollDesk(deskVisit, now);
            return;
        }
        if (route != null)
        {
            if (!route.IsCompleted)
            {
                if (provider != navigation.VisitProvider || !Owns() || snapshot.Navex.Yield || snapshot.Vnav.Yield)
                    End("原旅馆路线已停止或其他导航接管。");
                return;
            }
            if (client.TerritoryType == destinationRoom.Id)
            { End($"已进入{destinationRoom.Name}。"); return; }
            if (!route.IsCompletedSuccessfully || client.TerritoryType != InnDesk.For(destinationRoom.Id).Zone)
            { End($"未到达{destinationRoom.Name}前台，已停止，未重复发起跨区行程。"); return; }
            route = null;
            provider = null;
            mayTeleport = false;
            BeginDesk(now);
            return;
        }
        if (snapshot.Yield) { End("其他导航正在工作或暂停，未发起旅行。"); return; }
        if (prefs.ManualActions?.Holding == true && now - requested < 3000) return;
        if (prefs.ManualActions?.Holding == true || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.OccupiedInCutSceneEvent] ||
            gui.GameUiHidden || crystals.ConfirmPending)
        { End("请先结束读条、对话或当前操作。"); return; }

        if (journey == Trip.Crystal)
        {
            if (crystals.InParty) { End("组队中不会发起可能向队友发送邀请的大水晶传送。"); return; }
            if (chosenCrystal == null)
            {
                var rows = crystals.ReadList(true);
                var matches = rows.Where(q => string.Equals(q.Name, argument, StringComparison.OrdinalIgnoreCase) ||
                    Kind(q) == Wayfinder.Residence.None && CrystalKey(q.Id) == argument).Take(2).ToArray();
                if (matches.Length == 1) chosenCrystal = matches[0];
            }
            if (chosenCrystal is not { } quote) { End("没有唯一匹配的已解锁水晶，请输入完整名称或编号。"); return; }
            if (Kind(quote) != Wayfinder.Residence.None && player.HomeWorld.RowId != source)
            { End("请先回原服，再使用住宅直达。"); return; }
            if (prefs.Current.FlagFare == FlagRoute.FreeOnly && quote.Cost > 0)
            { End("当前设置为不许付款，未发起付费传送。"); return; }
            if (!crystals.TryTeleport(quote, quote.Cost, out var reason))
            { End(reason); return; }
            transfer = quote;
            visitInputs = prefs.ManualActions?.VisitInputs ?? visitInputs;
            requested = now;
            Stage(reason);
            return;
        }
        LaunchInn();
    }

    private void LaunchInn()
    {
        if (destinationRoom.Id == 0)
        {
            var preferred = prefs.Current.TravelInn;
            if (argument.Length > 0)
            {
                preferred = TravelCatalog.Exact(Inns.Select(r => (r.Id, r.Name)), argument);
                if (preferred == 0) { End("请使用完整旅馆名或客房区域编号。"); return; }
            }
            var costs = crystals.Read().GroupBy(q => q.Id).ToDictionary(g => g.Key, g => g.Min(q => q.Cost));
            destinationRoom = TravelCatalog.Choose(Inns, preferred, client.TerritoryType, costs);
        }
        if (destinationRoom.Id == 0) { End("无法自动选定旅馆，请指定一座旅馆。"); return; }
        if (client.TerritoryType == destinationRoom.Id) { End($"已在{destinationRoom.Name}。"); return; }
        var desk = InnDesk.For(destinationRoom.Id);
        if (desk.Zone == 0) { End("没有核实这家旅馆的前台。"); return; }
        LaunchToPoint(desk.Zone, desk.Position, destinationRoom.Name + "前台", 2.75f);
    }

    private void LaunchToPoint(uint zone, Vector3 point, string label, float tolerance)
    {
        var mtr = navigation.VisitProvider;
        if (mtr == null || !deskGate.Matches(mtr) || !mineGate.Matches(mtr) || !stopGate.Matches(mtr) ||
            mineGate.Handler is not Func<bool> || stopGate.Handler is not Func<Task> ||
            deskGate.Handler is not { } endpoint || !FlagRoute.Accepts(mtr, endpoint.Method))
        { End(navigation.VisitNotice() ?? "需要支持范围寻路的 MappingTheRealm，请检查版本和启用状态。"); return; }
        var fare = prefs.Current.FlagFare;
        var requestedMount = prefs.Current.FlagMount;
        var mount = FlagRoute.ResolveMount(requestedMount, requestedMount > 0 && MountUnlocked((uint)requestedMount));
        var local = client.TerritoryType == zone;
        var options = FlagRoute.Options(local ? FlagRoute.FreeOnly : fare, mount, local);
        // The Limsa lift is a free zone transition. Let MTR use it even
        // under a zero-gil budget. Stop outside the room, before talking.
        options["UseWarps"] = !local;
        options["UseAethernet"] = true;
        options["LandAndDismount"] = true;
        mayTeleport = FlagRoute.ConfigureTeleport(options, crystals.InParty);
        provider = mtr;
        route = toDesk.InvokeFunc(zone, point, tolerance, true, options);
        Observe(route);
        Stage($"正在前往{label}，{FlagRoute.FareName(local ? FlagRoute.FreeOnly : fare)}。");
    }

    private static unsafe bool MountUnlocked(uint id)
    {
        if (id is 0 or > ushort.MaxValue || PlayerState.Addresses.Instance.Value == 0 ||
            PlayerState.MemberFunctionPointers.IsMountUnlocked == null) return false;
        var state = PlayerState.Instance();
        return state != null && state->IsMountUnlocked(id);
    }
}
