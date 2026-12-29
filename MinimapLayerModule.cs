using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using static LocalToolkit.NativeUiLayers;
using Unit = LocalToolkit.JobGaugeOrder.Unit;

namespace LocalToolkit;

public enum MinimapLayer { Original, Top, Bottom }

internal sealed class MinimapLayerModule : IDisposable
{
    private const string Name = "_NaviMap";
    private const string RestoreKey = "LocalToolkit.Minimap.Restore.v1";
    private const string OrderKey = "LocalToolkit.Minimap.Order.v1";
    private long[]? carry = AppDomain.CurrentDomain.GetData(RestoreKey) as long[];
    private bool announced;
    private bool firstMap = true;
    private const string Native = "由游戏管理原生小地图的显示顺序。";
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IGameGui gameGui;
    private readonly IAddonLifecycle lifecycle;
    private readonly IPluginLog log;
    private Move? owned;
    private MinimapLayer mode;
    private long nextCheck;
    private int failures;
    private bool disposed;
    private string? reported;
    private Unit observed;
    private MinimapFrame drawing, sample;
    private static readonly string[] References = [Name, "ChatLog", "ChatLogPanel_0", "_ActionBar", "_PartyList",
        "_ActionBar01", "_ActionBar02", "_ActionBar03", "_ActionBar04", "_ActionBar05", "_ActionBar06",
        "_ActionBar07", "_ActionBar08", "_ActionBar09", "_ActionCross", "_ParameterWidget", "_MainCommand", "_TargetInfo",
        QuickPanelOrder.AddonName];
    internal ToolboxPreferences Preferences { get; }
    internal string Status { get; private set; } = Native;

    internal MinimapLayerModule(ToolboxPreferences preferences, IFramework framework, IClientState client,
        IGameGui gameGui, IAddonLifecycle lifecycle, IPluginLog log)
    {
        Preferences = preferences;
        this.framework = framework;
        this.client = client;
        this.gameGui = gameGui;
        this.lifecycle = lifecycle;
        this.log = log;
        try
        {
            lifecycle.RegisterListener(AddonEvent.PreFinalize, Name, OnFinalize);
            lifecycle.RegisterListener(AddonEvent.PreDraw, References, OnDraw);
            framework.Update += Update;
        }
        catch
        {
            lifecycle.UnregisterListener(OnFinalize);
            lifecycle.UnregisterListener(OnDraw);
            throw;
        }
    }

    private unsafe void OnDraw(AddonEvent evt, AddonArgs args)
    {
        if (disposed || mode == MinimapLayer.Original || observed == default) return;
        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null) return;
        var unit = new Unit((nint)addon, addon->Id);
        drawing.Record(unit, addon->DepthLayer, addon->DrawOrderIndex, unit == observed);
    }

    private void OnFinalize(AddonEvent evt, AddonArgs args)
    {
        if (owned?.Target.Address == args.Addon.Address || carry is { Length: 10 } && carry[0] == (long)args.Addon.Address)
            Remember(null);
        observed = default;
        drawing = sample = default;
        reported = null;
        failures = 0;
        nextCheck = 0;
    }

    private void Update(IFramework sender)
    {
        if (disposed || sender.IsFrameworkUnloading) return;
        // A check only runs every 300 ms. Keep one complete intervening frame,
        // never merge draws from two frames even if the game skips a HUD pass.
        if (mode == MinimapLayer.Bottom) sample = drawing;
        else sample.Consider(drawing);
        drawing = default;
        var requested = Preferences.Current.MinimapOrder;
        if (!announced || mode != requested)
        {
            mode = requested;
            announced = true;
            AppDomain.CurrentDomain.SetData(OrderKey, mode == MinimapLayer.Top ? 3 : mode == MinimapLayer.Bottom ? 5 : 4);
            sample = default;
            reported = null;
            failures = 0;
            nextCheck = 0;
        }
        if (mode == MinimapLayer.Original && owned == null && carry == null) { Status = Native; return; }
        var now = Environment.TickCount64;
        if (now < nextCheck) return;
        if (failures > 3) failures = 0;
        nextCheck = now + (mode == MinimapLayer.Bottom ? 100 : 300);
        var frame = sample;
        sample = default;
        try { Refresh(mode, frame); }
        catch (Exception ex)
        {
            nextCheck = now + 30000;
            Status = "小地图层级暂时不可用，30 秒后重试。";
            log.Warning("小地图层级调整暂停。{Error}", DiagnosticPrivacy.Error(ex));
        }
    }

    private void Remember(Move? value, ushort parent = 0)
    {
        owned = value;
        carry = value != null ? PackMinimap(value, parent) : null;
        AppDomain.CurrentDomain.SetData(RestoreKey, carry);
    }

    private void Wait(string reason)
    {
        Status = reason;
        if (reported == reason) return;
        reported = reason;
        log.Information("[小地图层级] {Mode}，{Reason}", mode, reason);
    }

    private unsafe void Report(string stage, string status, RaptureAtkUnitManager* manager,
        AtkUnitBase* map, uint referenceDepth = 0, ushort referenceDraw = 0)
    {
        Status = status;
        if (reported == stage) return;
        reported = stage;
        LocateMinimap(manager->DepthLayers, new((nint)map, map->Id), map->DepthLayer,
            out var source, out var position);
        log.Information("[小地图层级] {Mode} {Stage}，ID {Id}，层/绘序 {Depth}/{Draw}，列表/位置 {List}/{Index}，父/宿主 {Parent}/{Host}，参照 {RefDepth}/{RefDraw}，{Status}",
            mode, stage, map->Id, map->DepthLayer, map->DrawOrderIndex, source, position,
            map->ParentId, map->HostId, referenceDepth, referenceDraw, status);
    }

    private unsafe void Refresh(MinimapLayer requested, MinimapFrame frame = default)
    {
        if (!client.IsLoggedIn)
        {
            if (owned != null || carry != null) Remember(null);
            observed = default;
            Wait("等待角色登录。");
            return;
        }
        var ui = RaptureAtkModule.Instance();
        if (ui == null || !ui->IsHudInitialized) { Wait("等待游戏界面就绪。"); return; }
        var manager = &ui->RaptureAtkUnitManager;
        if (manager->IsEditingHudLayout || manager->IsUiFading)
        {
            Wait("编辑界面或转场期间暂停调整。");
            return;
        }
        var map = gameGui.GetAddonByName(Name);
        if (map.IsNull || !map.IsReady || map.Id == 0 || map.Name != Name)
        {
            Wait("等待原生小地图就绪。");
            return;
        }
        var target = new Unit(map.Address, map.Id);
        var addon = (AtkUnitBase*)map.Address;
        if (observed != target)
        {
            observed = target;
            failures = 0;
            reported = null;
            var previous = ResumeMinimap(manager->DepthLayers, target, addon->DepthLayer, addon->ParentId, carry,
                firstMap && requested != MinimapLayer.Original);
            firstMap = false;
            if (previous != null)
            {
                log.Information("[小地图层级] {Origin}，当前层 {Layer}，原始层 {Original}。",
                    carry == null ? "接续旧版残留层级，保留原生层，不猜测邻居" : "接续同一小地图的还原位置",
                    addon->DepthLayer, previous.OriginalPlace.Layer);
                Remember(previous, addon->ParentId);
            }
            else if (owned != null || carry != null) Remember(null);
        }
        if (owned != null && addon->DepthLayer != owned.DestinationDepth && requested == MinimapLayer.Original) Remember(null);
        if (requested == MinimapLayer.Original)
        {
            if (owned == null) { Status = Native; return; }
            if (AtkUnitManager.MemberFunctionPointers.SetAddonDepthLayerAndOrder != null &&
                MinimapRestore(manager->DepthLayers, owned, out var prior) &&
                manager->SetAddonDepthLayerAndOrder(addon, prior.Layer, prior.Before.Id, prior.After.Id))
            {
                Remember(null);
                Report("还原", Native, manager, addon);
            }
            else Report("待还原", "等待恢复小地图原有的层级和邻居。", manager, addon);
            return;
        }

        if (gameGui.GameUiHidden) { Wait("等待原生小地图显示。"); return; }
        bool top = requested == MinimapLayer.Top;
        var depth = addon->DepthLayer;
        var changing = (manager->Flags & AtkUnitManagerFlags.UnitListsChanged) != 0;
        if (!map.IsVisible || !top && !MinimapShown(addon)) { Wait("等待原生小地图显示。"); return; }
        if (reported == null) Report("初始", "核对当前顺序。", manager, addon);
        if (!MinimapPlacement(manager->DepthLayers, target, depth, top, out var move,
            out var destination, out var placed))
        {
            Report("未定位", "小地图所在的原生列表暂时无法调整。", manager, addon);
            return;
        }
        if (placed)
        {
            failures = 0;
            if (!top)
            {
                if (!frame.HasMap(target, depth))
                {
                    Report("置底待绘制", "小地图已在最底层首位，等待显示。", manager, addon);
                    return;
                }
                var audit = InspectFloor(manager->DepthLayers, addon);
                var stage = audit.Earlier > 0 ? "置底绘序待核对" :
                    audit.Later == 0 || audit.Unknown > 0 ? "置底位置已核对" : "置底绘序已核对";
                Status = $"原生第 {depth} 层首位。晚于小地图绘制 {audit.Later}，早于 {audit.Earlier}，绘序不明 {audit.Unknown}。";
                if (stage != reported) Report(stage, Status, manager, addon);
                return;
            }
            if (changing)
            {
                if (reported != "已核对") Report("待刷新", "等待游戏刷新绘制顺序。", manager, addon);
                return;
            }
            var later = frame.AfterHud(target, addon->DepthLayer);
            if (later == null)
            {
                if (frame.HasReference && frame.HasMap(target, addon->DepthLayer))
                {
                    Report("绘制交错", "同一帧内有普通窗口先于小地图绘制，也有窗口晚于它绘制。",
                        manager, addon, frame.ReferenceDepth, frame.ReferenceDraw);
                    return;
                }
                VerifyIndex(manager, addon, frame.HasReference);
                return;
            }
            if (!later.Value)
            {
                Report("绘序不符", "小地图仍早于普通界面绘制。",
                    manager, addon, frame.ReferenceDepth, frame.ReferenceDraw);
                return;
            }
            Report("已核对", "小地图晚于普通 HUD 绘制，已复查同层可见窗口。",
                manager, addon, frame.ReferenceDepth, frame.ReferenceDraw);
            return;
        }
        if (top && depth == destination.Layer && changing)
        {
            Report("等待同层刷新", "等待游戏重排后复核。", manager, addon);
            return;
        }
        if (failures >= 3)
        {
            failures = 4;
            nextCheck = Environment.TickCount64 + 10000;
            Report("暂缓", "小地图未能保持指定顺序，10 秒后重新核对。", manager, addon);
            return;
        }
        var snapshot = owned == null ? move : owned with { DestinationDepth = destination.Layer };
        var canMove = AtkUnitManager.MemberFunctionPointers.SetAddonDepthLayer != null;
        var canPlace = AtkUnitManager.MemberFunctionPointers.SetAddonDepthLayerAndOrder != null;
        var byId = depth != destination.Layer && canMove &&
            (top ? failures == 0 : destination.After.Id == 0 && failures == 0 || failures == 1 || !canPlace);
        var accepted = byId ? manager->SetAddonDepthLayer(target.Id, destination.Layer) :
            canPlace && manager->SetAddonDepthLayerAndOrder(addon, destination.Layer, destination.Before.Id, destination.After.Id);
        // The CN client can reject same-layer changes. Reinsert only the
        // minimap, via its adjacent list, before this framework update ends.
        // Re-read both lists after changing layers; never reuse a stale peer.
        if (!top && depth == destination.Layer && (!accepted || failures != 0) &&
            canMove && canPlace && observed == target)
        {
            var layers = manager->DepthLayers;
            if (layers.Length > 1 && layers[^2].Count < layers[^2].Entries.Length &&
                manager->SetAddonDepthLayer(target.Id, depth - 1) && observed == target)
            {
                Remember(snapshot with { DestinationDepth = depth - 1 }, addon->ParentId);
                accepted = MinimapPlacement(layers, target, depth - 1, false,
                    out _, out var fresh, out _) && fresh.Layer == depth &&
                    manager->SetAddonDepthLayerAndOrder(addon, depth, 0, fresh.After.Id);
            }
        }
        if (accepted && observed == target) Remember(snapshot, addon->ParentId);
        ++failures;
        if (observed == target)
            Report((byId ? "跨层" : "按邻居排序") + (accepted ? "已提交" : "被拒绝"),
                accepted ? $"等待核对第 {destination.Layer} 层的实际位置。" : "游戏暂未接受调整，将重新核对。", manager, addon);
    }

    private unsafe void VerifyIndex(RaptureAtkUnitManager* manager, AtkUnitBase* addon, bool hasReference)
    {
        for (var i = 1; i < References.Length; ++i)
        {
            var window = gameGui.GetAddonByName(References[i]);
            if (window.IsNull || !window.IsReady || !window.IsVisible || window.Name != References[i]) continue;
            var hud = (AtkUnitBase*)window.Address;
            if (!TopIndexMatches(addon->DepthLayer, addon->DrawOrderIndex, hud->DepthLayer, hud->DrawOrderIndex))
                continue;
            Report(hasReference ? "仅收到参照绘制" : "缺少参照绘制",
                "已核对上层位置和绘制索引，尚无同帧绘制记录。",
                manager, addon, hud->DepthLayer, hud->DrawOrderIndex);
            return;
        }
        Report("待参照", "已到指定层级，等待小地图与普通游戏界面在同一帧绘制。", manager, addon);
    }

    private void Restore()
    {
        if (owned == null || framework.IsFrameworkUnloading) return;
        try { Refresh(MinimapLayer.Original); }
        catch (Exception ex) { log.Warning("小地图顺序恢复失败。{Error}", DiagnosticPrivacy.Error(ex)); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (announced) AppDomain.CurrentDomain.SetData(OrderKey, null);
        framework.Update -= Update;
        try
        {
            lifecycle.UnregisterListener(OnFinalize);
            lifecycle.UnregisterListener(OnDraw);
        }
        finally
        {
            if (framework.IsInFrameworkUpdateThread) Restore();
            else if (!framework.IsFrameworkUnloading && owned != null) _ = framework.RunOnFrameworkThread(Restore);
        }
    }
}
