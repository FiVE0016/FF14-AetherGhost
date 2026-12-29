using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using static LocalToolkit.JobGaugeOrder;

namespace LocalToolkit;

/// <summary>Snapshots contain identities only. Resolve a live addon again before every restore.</summary>
internal static unsafe class NativeUiLayers
{
    internal sealed record Move(string Name, Unit Target, Place OriginalPlace, int OriginalLayerIndex, uint DestinationDepth);

    // Use actual PreDraw callbacks, without relying on numeric index ranges.
    // On CN ordinary windows draw on layer 4. Lower layer numbers draw later.
    internal const uint MapFront = 3, MapBack = 5, MapBehindHud = 6;

    // Only try the extra layer after a proven conflict. Reject it for the
    // lifetime of this addon if normal HUD draws repeatedly contradict it.
    internal struct MinimapBackCheck
    {
        private int badFrames;
        private bool verified;
        internal bool Blocked { get; private set; }
        internal void Reject() => Blocked = true;
        internal void Pause() => badFrames = 0;
        internal void Observe(bool reference, bool mapDrawn, bool conflict)
        {
            if (Blocked) return;
            // Once this map has actually drawn behind the HUD, missing a
            // callback is not evidence of an unusable layer. Only a new
            // series of visibly conflicting draws can disprove that order.
            if (!reference || verified && !mapDrawn) { Pause(); return; }
            if (mapDrawn && !conflict)
            {
                verified = true;
                Pause();
            }
            else if (++badFrames >= 3) Reject();
        }
    }

    internal static bool MinimapShown(AtkUnitBase* map) =>
        map->IsVisible && map->Alpha != 0 && map->UiFlagsHideCount == 0 && map->NumBlockingAddons == 0 &&
        (map->VisibilityState & AtkUnitBaseVisibilityState.TransitionComplete) != 0 &&
        (map->AppliedVisibilityState & AtkUnitBaseVisibilityState.Hide) == 0;

    internal struct MinimapFrame
    {
        private Unit target;
        private uint depth;
        private int sequence, map, first, last;
        internal ushort ReferenceDraw { get; private set; }
        internal uint ReferenceDepth { get; private set; }
        internal bool HasMap(Unit unit, uint layer) => map != 0 && target == unit && depth == layer;
        internal bool HasReference => first != 0;
        internal void Consider(in MinimapFrame frame)
        {
            if (frame.HasReference && (frame.map != 0 || map == 0) || !HasReference) this = frame;
        }

        internal void Record(Unit unit, uint layer, ushort draw, bool minimap)
        {
            if (unit.Address == 0 || unit.Id == 0 || draw == ushort.MaxValue) return;
            if (minimap)
            {
                target = unit;
                depth = layer;
                map = ++sequence;
            }
            else if (layer is QuickPanelOrder.Normal or MapBack)
            {
                // Only ordinary HUD names have a listener. A hotbar may
                // move to layer 5 without changing its identity.
                last = ++sequence;
                if (first != 0) return;
                first = last;
                ReferenceDepth = layer;
                ReferenceDraw = draw;
            }
        }

        internal bool? AfterHud(Unit unit, uint layer) =>
            !HasMap(unit, layer) || !HasReference ? null :
            map > last ? true : map < first ? false : null;
    }

    // A separate, weaker result for UI states with no complete PreDraw pair.
    // Require both a managed depth and the index direction observed on CN.
    internal static bool MinimapIndexMatches(bool top, uint depth, ushort draw, uint otherDepth, ushort other) =>
        otherDepth is QuickPanelOrder.Normal or MapBack && (top ? depth == MapFront : depth is MapBack or MapBehindHud) &&
        draw is > 0 and < ushort.MaxValue && other is > 0 and < ushort.MaxValue &&
        (top ? draw > other : draw < other);

    // Some HUD lists contain placeholders and siblings in transition. Only
    // resolve live neighbours on the requested layer. Never use a cached pointer.
    private static bool MapList(ref AtkUnitList layer, uint depth, Unit map, Span<Unit> items,
        out int count, out int position, out int gauges)
    {
        count = gauges = 0;
        position = -1;
        if (layer.Count > layer.Entries.Length || layer.Count > items.Length) return false;
        var entries = layer.Entries;
        for (var i = 0; i < layer.Count; i++)
        {
            var unit = entries[i].Value;
            if (unit == null) continue;
            if ((nint)unit == map.Address || unit->Id == map.Id)
            {
                if (position != -1 || (nint)unit != map.Address || unit->Id != map.Id ||
                    unit->DepthLayer != depth) return false;
                position = count;
            }
            if (unit->Id == 0 || unit->DepthLayer != depth) continue;
            if (count == gauges && unit->Name.StartsWith("JobHud"u8)) ++gauges;
            items[count++] = new((nint)unit, unit->Id);
        }
        return true;
    }

    internal static bool LocateMinimap(Span<AtkUnitList> layers, Unit map, uint depth,
        out int source, out int position)
    {
        source = position = -1;
        if (map.Id == 0 || map.Address == 0) return false;
        for (var i = 0; i < layers.Length; ++i)
        {
            ref var layer = ref layers[i];
            if (layer.Count > layer.Entries.Length) return false;
            for (var j = 0; j < layer.Count; ++j)
            {
                var live = layer.Entries[j].Value;
                if ((nint)live != map.Address) continue;
                if (source >= 0 || live->Id != map.Id || live->DepthLayer != depth) return false;
                source = i;
                position = j;
            }
        }
        return source >= 0;
    }

    internal static bool MinimapPlacement(Span<AtkUnitList> layers, Unit map, uint depth,
        bool top, bool gaugesBehind, out Move move, out Place destination, out bool placed,
        bool allowBehindHud = true, bool frameConflict = false)
    {
        move = null!;
        destination = default;
        placed = false;
        Span<Unit> items = stackalloc Unit[256];
        if (depth > MapBehindHud ||
            !LocateMinimap(layers, map, depth, out var source, out _) ||
            !TryBackLayer(source, depth, out var back) ||
            !MapList(ref layers[source], depth, map, items, out var count, out var position, out _) ||
            position < 0) return false;
        var original = Original(depth, items[..count], position);
        // The native layer-change call rejects same-layer neighbour requests.
        // Keep the original HUD layer when possible. After a real conflict move
        // the map alone one layer below, not the other HUDs sharing its layer.
        var deeper = !top && allowBehindHud && (depth == MapBehindHud || depth == MapBack &&
            (frameConflict || ConflictingPeer((AtkUnitBase*)map.Address, items[..count], false) != default));
        var nextDepth = top ? MapFront : deeper ? MapBehindHud : MapBack;
        var target = (int)(nextDepth - back);
        if ((uint)target >= layers.Length ||
            !MapList(ref layers[target], nextDepth, map, items, out count, out var current, out var gauges) ||
            (source != target && (layers[target].Count == items.Length || current >= 0))) return false;
        var list = items[..count];
        var first = gaugesBehind ? gauges : 0;
        // Depth alone is insufficient if an ordinary window shares the layer.
        // Reorder only against visible peers with a verified draw index. Never
        // chase the end of a list containing overlays, placeholders or gauges.
        if (source == target)
        {
            var anchor = ConflictingPeer((AtkUnitBase*)map.Address, list, top);
            if (anchor == default) { placed = true; return true; }
            destination = top ? new(nextDepth, anchor, default) : new(nextDepth, default, anchor);
        }
        else
            destination = top ? new Place(nextDepth, list.IsEmpty ? default : list[^1], default)
                              : BehindUi(nextDepth, list, first);
        move = new("_NaviMap", map, original, source, nextDepth);
        return true;
    }

    private static Unit ConflictingPeer(AtkUnitBase* map, ReadOnlySpan<Unit> list, bool top)
    {
        var index = map->DrawOrderIndex;
        if (index is 0 or ushort.MaxValue) return default;
        Unit found = default;
        foreach (var item in list)
        {
            // Every pointer here was read from the current native list just above.
            var other = (AtkUnitBase*)item.Address;
            if (other == map || item.Id == map->ParentId || item.Id == map->HostId ||
                other->ParentId == map->Id || other->HostId == map->Id ||
                !other->IsReady || !other->IsVisible || other->Alpha == 0 || other->UiFlagsHideCount != 0)
                continue;
            var order = other->DrawOrderIndex;
            if (order is 0 or ushort.MaxValue || (top ? order <= index : order >= index)) continue;
            var name = other->Name;
            if (name.StartsWith("JobHud"u8) || top && QuickPanelOrder.MatchesName(name)) continue;
            if (other->WindowNode == null && !QuickPanelOrder.MatchesName(name) &&
                !name.StartsWith("_MainCommand\0"u8) && !name.StartsWith("_ActionBar"u8) &&
                !name.StartsWith("_ActionCross"u8) && !name.StartsWith("ChatLog"u8) &&
                !name.StartsWith("_PartyList\0"u8) && !name.StartsWith("_ParameterWidget\0"u8) &&
                !name.StartsWith("_TargetInfo"u8) && !name.StartsWith("AreaMap\0"u8)) continue;
            found = item;
            index = order;
        }
        return found;
    }

    // Hand off only primitive identity values across hot reloads, never references
    // to the old assembly. These numbers are compared, never dereferenced.
    internal static long[] PackMinimap(Move move, ushort parent) =>
        [(long)move.Target.Address, move.Target.Id, parent, move.OriginalLayerIndex, move.OriginalPlace.Layer,
         (long)move.OriginalPlace.Before.Address, move.OriginalPlace.Before.Id,
         (long)move.OriginalPlace.After.Address, move.OriginalPlace.After.Id, move.DestinationDepth];

    internal static Move? ResumeMinimap(Span<AtkUnitList> layers, Unit target, uint depth, ushort parent,
        long[]? data, bool adoptLegacy)
    {
        if (depth is not (MapFront or MapBack or MapBehindHud) ||
            !LocateMinimap(layers, target, depth, out var source, out _) ||
            !TryBackLayer(source, depth, out var offset)) return null;
        var regular = (int)(QuickPanelOrder.Normal - offset);
        if ((uint)regular >= layers.Length) return null;
        if (data is { Length: 10 } && data[0] == (long)target.Address && data[1] == target.Id &&
            data[2] == parent && data[3] == regular && data[4] == QuickPanelOrder.Normal && data[9] == depth)
        {
            var place = new Place(QuickPanelOrder.Normal, new((nint)data[5], (ushort)data[6]),
                new((nint)data[7], (ushort)data[8]));
            return new("_NaviMap", target, place, regular, depth);
        }
        // Upgrade from builds without a reload hand-off: this CN addon's native
        // layer is 4. Never invent original neighbour IDs, or adopt on Original.
        if (!adoptLegacy || data != null || depth == MapBehindHud) return null;
        return new("_NaviMap", target, new(QuickPanelOrder.Normal, default, default), regular, depth);
    }

    internal static bool MinimapRestore(Span<AtkUnitList> layers, Move move, out Place place)
    {
        place = default;
        var index = move.OriginalLayerIndex;
        var prior = move.OriginalPlace;
        Span<Unit> items = stackalloc Unit[256];
        if ((uint)index >= layers.Length || !TryBackLayer(index, prior.Layer, out var back) ||
            !LocateMinimap(layers, move.Target, move.DestinationDepth, out var source, out _) ||
            !TryBackLayer(source, move.DestinationDepth, out var actual) || actual != back ||
            !MapList(ref layers[index], prior.Layer, move.Target, items, out var count, out _, out _) ||
            (source != index && layers[index].Count >= items.Length)) return false;
        var list = items[..count];
        place = new(prior.Layer, list.Contains(prior.Before) ? prior.Before : default,
            list.Contains(prior.After) ? prior.After : default);
        return true;
    }

    // Check only the two ordinary layers involved. Never follow a cached pointer or
    // use an unrelated unit as a reference for raising or restoring the panel.
    internal static bool CanChangeLayer(Span<AtkUnitList> layers, Unit panel, uint depth, uint target)
    {
        if (panel.Id == 0 || panel.Address == 0 ||
            (depth, target) is not ((QuickPanelOrder.Normal, QuickPanelOrder.Raised) or
                (QuickPanelOrder.Raised, QuickPanelOrder.Normal))) return false;
        var found = false;
        for (var offset = 0; offset <= 1; ++offset)
        {
            var src = (int)depth - offset;
            var dst = (int)target - offset;
            if (src >= layers.Length || dst >= layers.Length) continue;
            ref var source = ref layers[src];
            ref var destination = ref layers[dst];
            if (source.Count > source.Entries.Length || destination.Count > destination.Entries.Length) return false;
            for (var i = 0; i < source.Count; ++i)
            {
                var live = source.Entries[i].Value;
                if ((nint)live != panel.Address) continue;
                if (found || live->Id != panel.Id || live->DepthLayer != depth ||
                    destination.Count == destination.Entries.Length) return false;
                for (var j = 0; j < destination.Count; ++j)
                    if (destination.Entries[j].Value == null || destination.Entries[j].Value == live) return false;
                found = true;
            }
        }
        return found;
    }

    internal static bool FindLayer(Span<AtkUnitList> layers, uint depth, Unit target, Span<Unit> buffer,
        out int layerIndex, out int index)
    {
        index = -1;
        for (layerIndex = 0; layerIndex < layers.Length; layerIndex++)
        {
            if (!TryBackLayer(layerIndex, depth, out _) ||
                !ReadLayer(ref layers[layerIndex], depth, buffer, out _)) continue;
            index = buffer[..layers[layerIndex].Count].IndexOf(target);
            if (index >= 0) return true;
        }
        return false;
    }

    internal static bool ReadLayer(ref AtkUnitList layer, uint depth, Span<Unit> buffer, out int leadingGauges)
    {
        leadingGauges = 0;
        if (layer.Count > layer.Entries.Length || layer.Count > buffer.Length) return false;
        var entries = layer.Entries;
        for (var i = 0; i < layer.Count; i++)
        {
            var unit = entries[i].Value;
            if (unit == null || unit->Id == 0 || unit->DepthLayer != depth) return false;
            buffer[i] = new((nint)unit, unit->Id);
            if (i == leadingGauges && unit->Name.StartsWith("JobHud"u8)) leadingGauges++;
        }
        return true;
    }

    internal static bool RestoreOne(IGameGui gameGui, RaptureAtkUnitManager* manager, Move move)
    {
        var current = gameGui.GetAddonByName(move.Name);
        if (current.IsNull || !current.IsReady || current.Name != move.Name ||
            new Unit(current.Address, current.Id) != move.Target) return true;
        var addon = (AtkUnitBase*)current.Address;
        if (addon->DepthLayer != move.DestinationDepth) return true;

        var layers = manager->DepthLayers;
        var index = move.OriginalLayerIndex;
        var prior = move.OriginalPlace;
        Span<Unit> buffer = stackalloc Unit[256];
        if ((uint)index >= layers.Length ||
            !FindLayer(layers, move.DestinationDepth, move.Target, buffer, out var from, out _) ||
            !ReadLayer(ref layers[index], prior.Layer, buffer, out _) ||
            (from != index && layers[index].Count == buffer.Length)) return false;

        var layer = buffer[..layers[index].Count];
        return manager->SetAddonDepthLayerAndOrder(addon, prior.Layer, prior.PreviousId(layer), prior.NextId(layer));
    }
}
