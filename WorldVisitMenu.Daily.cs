using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LocalToolkit;

internal sealed unsafe partial class WorldVisitMenu
{
    private const string DailyList = "DRFastWorldTravel";
    private bool dailySent;
    internal bool DailyPending => dailySent && phase == Phase.Confirm;
    private (uint Id, uint Button, int Event, int Digest, int Rows)? dailyButton;

    internal static bool CanChooseDaily(string sought, string label, int matches, int events,
        bool enabled, bool current, bool submitted) =>
        !submitted && !current && enabled && matches == 1 && events == 1 &&
        !string.IsNullOrWhiteSpace(sought) && label.Trim() == sought;

    // Daily creates its own AtkUnitBase and registers a listener for each button.
    // Its node IDs and event parameters change every time the window is created.
    // Do not use the native world's row index, a fixed column or a screen position.
    private WorldVisitMenuState ChooseDaily(AtkUnitBase* unit, long now)
    {
        var nodes = unit->UldManager.NodeList;
        var size = unit->UldManager.NodeListCount;
        if (nodes == null || size is 0 or > 512 || unit->RootNode == null ||
            unit->Alpha == 0 || unit->UiFlagsHideCount != 0 ||
            AtkComponentBase.MemberFunctionPointers.GetComponentType == null)
        {
            dailyButton = null;
            return WorldVisitMenuState.Waiting;
        }
        var digest = new HashCode();
        var matches = 0;
        var rows = 0;
        var clicks = 0;
        var enabled = false;
        var matched = "";
        uint buttonId = 0;
        AtkEvent* click = null;
        for (int i = 0; i < size; i++)
        {
            var node = nodes[i];
            if (node == null || (ushort)node->Type < 1000 || !node->IsVisible()) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->OwnerNode != (AtkComponentNode*)node ||
                component->GetComponentType() != ComponentType.Button) continue;
            var button = (AtkComponentButton*)component;
            var text = button->ButtonTextNode;
            if (text == null || text->NodeText.AsSpan().Length is < 1 or > 128) continue;
            // The home-world paw is a SeString icon payload, not part of the label.
            var label = MemoryHelper.ReadSeStringNullTerminated((nint)text->NodeText.StringPtr.Value).TextValue.Trim();
            if (!knownWorlds.Contains(label)) continue;
            rows++;
            digest.Add(label, StringComparer.Ordinal);
            digest.Add(node->NodeId);
            if (label != name) continue;
            matched = label;
            matches++;
            buttonId = node->NodeId;
            enabled = button->IsEnabled && (node->NodeFlags & NodeFlags.Enabled) != 0;
            var e = node->AtkEventManager.Event;
            for (int k = 0; k < 20 && e != null; k++, e = e->NextEvent)
            {
                if (e->State.EventType != AtkEventType.ButtonClick || e->Listener == null ||
                    e->Node != node || e->Target != (AtkEventTarget*)node) continue;
                click = e;
                clicks++;
            }
        }
        Trace += $"，识别世界 {rows}，目标匹配 {matches}，按钮可用 {enabled}，点击事件 {clicks}";
        if (matches > 1 || clicks > 1) return Block("Daily 目标世界或按钮事件有歧义，未选择。");
        if (click == null || !CanChooseDaily(name, matched, matches, clicks, enabled, destination == origin, dailySent))
        {
            dailyButton = null;
            return now - since < 6000 ? WorldVisitMenuState.Waiting :
                Block("Daily 列表中没有唯一可用的目标服务器，未提交。");
        }

        var key = ((uint)unit->Id, buttonId, (int)click->Param, digest.ToHashCode(), rows);
        if (dailyButton != key)
        {
            dailyButton = key;
            stableSince = now;
            return WorldVisitMenuState.Waiting;
        }
        if (now - stableSince < 500) return WorldVisitMenuState.Waiting;
        if (Visible(DailyList) != unit || player.ContentId != character || player.CurrentWorld.RowId != origin ||
            Visible("SelectYesno") != null || !InRange(homeCrystal))
            return Block("选服前大水晶或窗口状态变化，未点击。");
        dailySent = true;
        Transition(Phase.Confirm, now, $"已向 Daily 提交{name}，等待确认或直接排队。");
        AtkEventData data = default;
        click->Listener->ReceiveEvent(AtkEventType.ButtonClick, (int)click->Param, click, &data);
#if JOURNAL
        JourneyJournal.Note("已向 Daily 提交跨服目标", "等待确认或排队");
#endif
        return WorldVisitMenuState.Waiting;
    }
}
