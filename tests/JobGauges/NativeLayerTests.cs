#if TEST_NATIVE_LAYERS
using FFXIVClientStructs.FFXIV.Component.GUI;
using static LocalToolkit.JobGaugeOrder;
using static LocalToolkit.NativeUiLayers;
using Panel = LocalToolkit.QuickPanelOrder;

// Only managed test storage and stack data. Never call a game method.
internal static unsafe class NativeLayerTests
{
    internal static void Run(Action<bool, string> check)
    {
        var storage = new AtkUnitManager[1];
        var layers = storage[0].DepthLayers;
        check(layers.Length == 13 && layers[^1].Entries.Length == 256, "Native layer bounds match API 15");

        AtkUnitBase quick = default, gauge = default, next = default;
        quick.Id = 12;
        gauge.Id = 13;
        next.Id = 14;
        // Set the depth field only on these zeroed fixtures. DepthLayer's public setter
        // dispatches to a native virtual method that is not present outside the game.
        quick.Flags198 = gauge.Flags198 = next.Flags198 = 3u << 16;
        "QuickPanel\0"u8.CopyTo(quick.Name);
        "JobHudWAR0\0"u8.CopyTo(gauge.Name);
        "QuickPanelSetting\0"u8.CopyTo(next.Name);
        var panel = new Unit((nint)(&quick), quick.Id);
        ref var source = ref layers[3];
        source.Entries[0] = &gauge;
        source.Entries[1] = &quick;
        source.Entries[2] = &next;
        source.Count = 3;
        Span<Unit> buffer = stackalloc Unit[256];
        check(Panel.MatchesName(quick.Name) && !Panel.MatchesName(next.Name), "Client fixed-size native names");
        check(FindLayer(layers, quick.DepthLayer, panel, buffer, out var layer, out var index) &&
            layer == 3 && index == 1, "Panel identified by layer, address and ID");
        var original = Original(quick.DepthLayer, buffer[..source.Count], index);
        check(ReadLayer(ref source, 3, buffer, out var leading) && leading == 1,
            "Only leading job gauges count toward gauge placement");

        // Preserve the gauge restoration test independently of panel layer selection.
        source.Entries[1] = &next;
        source.Count = 2;
        gauge.Id++;
        check(ReadLayer(ref source, 3, buffer, out _) && original.PreviousId(buffer[..2]) == 0 &&
            original.NextId(buffer[..2]) == next.Id, "Only surviving restore neighbor can be referenced");

        next.Flags198 = 4u << 16;
        check(!ReadLayer(ref source, 3, buffer, out _), "Reject a transient depth mismatch");
        source.Entries[1] = default;
        check(!ReadLayer(ref source, 3, buffer, out _), "Reject a transient empty entry");
        source.Count = 257;
        check(!ReadLayer(ref source, 3, buffer, out _), "Reject invalid count before reading any entry");

        CheckPanelLayers(check, 0);
        CheckPanelLayers(check, 1);
        CheckMinimap(check, 0);
        CheckMinimap(check, 1);
        CheckMinimapFrame(check);
    }

    private static void CheckMinimapFrame(Action<bool, string> check)
    {
        check(MapFront < Panel.Normal && TopIndexMatches(3, 271, 4, 164) &&
            !TopIndexMatches(5, 73, 4, 164) && !TopIndexMatches(3, 193, 4, 193) &&
            !TopIndexMatches(3, ushort.MaxValue, 4, 164), "front check still requires a valid later draw");
        var map = new Unit(54, 54);
        var hud = new Unit(28, 28);
        MinimapFrame frame = default;
        frame.Record(hud, 4, 164, false);
        frame.Record(map, 0, 377, true);
        check(frame.AfterHud(map, 0) == true, "observed CN layer 0 draws too late for bottom");
        frame = default;
        frame.Record(hud, 4, 194, false);
        frame.Record(map, 3, 275, true);
        check(frame.AfterHud(map, 3) == true && frame.ReferenceDraw == 194,
            "layer 3 draws after the ordinary HUD");
        check(frame.AfterHud(map, 5) == null && frame.AfterHud(new Unit(52, 54), 3) == null,
            "a layer change or recycled ID invalidates a frame");
        frame.Record(new Unit(3, 3), 4, 199, false);
        check(frame.AfterHud(map, 3) == null, "disagreeing ordinary references cannot confirm order");
        frame = default;
        frame.Record(map, 5, 70, true);
        frame.Record(hud, 5, 78, false);
        check(frame.AfterHud(map, 5) == false && frame.ReferenceDepth == 5,
            "visible action bars can share layer 5 with the minimap");
        frame.Record(hud, 4, 194, false);
        check(frame.AfterHud(map, 5) == false, "layer 5 draws before the ordinary HUD");
        MinimapFrame sample = default;
        sample.Consider(frame);
        frame = default;
        frame.Record(hud, 4, 194, false);
        frame.Record(map, 3, ushort.MaxValue, true);
        sample.Consider(frame);
        check(sample.AfterHud(map, 5) == false && sample.AfterHud(map, 3) == null,
            "an incomplete tick cannot overwrite a complete frame or borrow a draw for another layer");
        check(frame.AfterHud(map, 3) == null, "missing or invalid native map draws are not success");
        frame = default;
        frame.Record(hud, 5, 73, false);
        frame.Record(map, 5, 79, true);
        frame.Record(new Unit(2, 2), 4, 131, false);
        check(frame.HasReference && frame.HasMap(map, 5) && frame.AfterHud(map, 5) == null,
            "a layer 4 HUD drawn later cannot hide a layer 5 conflict");
        frame = default;
        frame.Record(map, 6, 41, true);
        frame.Record(hud, 5, 73, false);
        frame.Record(new Unit(2, 2), 4, 131, false);
        check(frame.AfterHud(map, 6) == false && !frame.EarlierHud(map, 6),
            "the old deeper layer precedes both HUD layers");
        frame = default;
        frame.Record(map, 12, 0, true);
        check(frame.HasMap(map, 12) && !frame.HasReference, "a first draw needs no other HUD present");
        frame = default;
        frame.Record(hud, 4, 201, false);
        frame.Record(map, 12, 10, true);
        frame.Record(new Unit(32, 32), 5, 204, false);
        check(frame.EarlierHud(map, 12) && !frame.EarlierHud(map, 5) &&
            !frame.EarlierHud(new Unit(53, 54), 12), "actual draw order can differ from cached indices");

        AtkUnitBase native = default;
        native.Flags1A1 = 1;
        native.Alpha = 255;
        native.AppliedVisibilityState = native.VisibilityState =
            AtkUnitBaseVisibilityState.Show | AtkUnitBaseVisibilityState.TransitionComplete;
        check(MinimapShown(&native) && !MinimapShown(null), "only a live visible minimap can be checked");
        native.NumBlockingAddons = 1;
        check(!MinimapShown(&native), "a blocked HUD must not trigger a rewrite");
        native.NumBlockingAddons = 0;
        native.UiFlagsHideCount = 1;
        check(!MinimapShown(&native), "HUD suppression cannot count as a failure");
        native.UiFlagsHideCount = 0;
        native.Alpha = 0;
        check(!MinimapShown(&native), "fully transparent map is hidden");
        native.Alpha = 255;
        native.VisibilityState = AtkUnitBaseVisibilityState.Show;
        check(!MinimapShown(&native), "the map is still fading in");
        native.VisibilityState |= AtkUnitBaseVisibilityState.TransitionComplete;
        native.AppliedVisibilityState = AtkUnitBaseVisibilityState.Hide;
        check(!MinimapShown(&native), "a map hidden by the game cannot trigger fallback");
    }

    private static void CheckMinimap(Action<bool, string> check, int offset)
    {
        var storage = new AtkUnitManager[1];
        var layers = storage[0].DepthLayers;
        AtkUnitBase map = default, hud = default, gauge = default, raised = default;
        map.Id = 1; hud.Id = 2; gauge.Id = 3; raised.Id = 4;
        map.ParentId = 31;
        map.Flags198 = hud.Flags198 = 4u << 16;
        gauge.Flags198 = 5u << 16;
        raised.Flags198 = 3u << 16;
        "JobHudBLM0\0"u8.CopyTo(gauge.Name);
        ref var normal = ref layers[4 - offset];
        ref var front = ref layers[3 - offset];
        ref var back = ref layers[^1];
        var floor = (uint)(layers.Length - 1 + offset);
        gauge.Flags198 = floor << 16;
        normal.Entries[0] = &hud;
        normal.Entries[1] = &map;
        normal.Count = 2;
        back.Entries[0] = &gauge;
        back.Count = 1;
        front.Entries[0] = &raised;
        front.Count = 1;
        var target = new Unit((nint)(&map), map.Id);
        check(MinimapPlacement(layers, target, 4, true, out var saved, out var top, out var done) &&
            !done && saved.OriginalPlace.Before.Id == hud.Id && top.Layer == 3 && top.Before.Id == raised.Id,
            "raise minimap after regular HUD, preserving its prior neighbor");
        check(MinimapPlacement(layers, target, 4, false, out _, out var bottom, out _) &&
            bottom.Layer == floor && bottom.Before == default && bottom.After.Id == gauge.Id,
            "bottom always precedes the first gauge regardless of its visibility");
        back.Count = 0;
        check(MinimapPlacement(layers, target, 4, false, out _, out bottom, out done) && !done &&
            bottom.Layer == floor && bottom.After == default && bottom.Before == default,
            "bottom goes straight to the final list when the list is empty");
        back.Count = 1;
        normal.Count = 1;
        map.Flags198 = 3u << 16;
        front.Entries[1] = &map;
        front.Count = 2;
        check(MinimapPlacement(layers, target, 3, true, out _, out _, out done) && done,
            "minimap already raised needs no additional move");
        check(!MinimapPlacement(layers, target with { Id = 9 }, 3, false, out _, out _, out _),
            "never restore recycled minimap identity");

        var label = $" (depth base {offset})";
        AtkUnitBase after = default, other = default, edge = default, gauge2 = default, replacement = default;
        after.Id = 5; other.Id = 6; edge.Id = 7; gauge2.Id = 8;
        after.Flags198 = 4u << 16;
        other.Flags198 = 8u << 16;
        edge.Flags198 = gauge2.Flags198 = floor << 16;
        "JobHudWAR0\0"u8.CopyTo(gauge2.Name);
        // Empty slots and units in transition must never become positioning anchors.
        map.Flags198 = 4u << 16;
        normal.Entries[1] = default;
        normal.Entries[2] = &other;
        normal.Entries[3] = &map;
        normal.Entries[4] = default;
        normal.Entries[5] = &after;
        normal.Count = 6;
        front.Entries[1] = default;
        front.Entries[2] = &other;
        front.Count = 3;
        back.Entries[1] = default;
        back.Entries[2] = &other;
        back.Entries[3] = &gauge2;
        back.Entries[4] = default;
        back.Entries[5] = &edge;
        back.Count = 6;
        check(MinimapPlacement(layers, target, 4, true, out saved, out top, out done) &&
            !done && top.Before.Id == raised.Id && top.After == default &&
            saved.Target == target && saved.OriginalLayerIndex == 4 - offset &&
            saved.OriginalPlace.Layer == 4 && saved.OriginalPlace.Before.Id == hud.Id &&
            saved.OriginalPlace.After.Id == after.Id, "sparse lists preserve both valid minimap neighbors" + label);
        check(MinimapPlacement(layers, target, 4, false, out _, out bottom, out done) &&
            !done && bottom.Before == default && bottom.After.Id == gauge.Id,
            "always precede all gauges despite holes in the back layer" + label);
        check(!MinimapPlacement(layers, target with { Address = (nint)(&after) }, 4, true, out _, out _, out _),
            "same minimap ID with a different address is not sufficient" + label);
        map.Flags198 = 2u << 16;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "reject a minimap whose own depth is stale" + label);
        map.Flags198 = 4u << 16;
        normal.Entries[4] = &map;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "reject duplicate minimap in source" + label);
        normal.Entries[4] = default;
        front.Entries[1] = &map;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "a second minimap reference in destination is not an unrelated stale entry" + label);
        replacement.Id = map.Id;
        replacement.Flags198 = 3u << 16;
        front.Entries[1] = &replacement;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "a recycled minimap ID in destination cannot be used as a neighbor" + label);
        front.Entries[1] = default;
        front.Count = 256;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "physical capacity, not the number of valid neighbors, limits cross-layer moves" + label);
        front.Count = 257;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "invalid minimap destination count" + label);
        front.Count = 3;
        normal.Count = 257;
        check(!MinimapPlacement(layers, target, 4, true, out _, out _, out _),
            "invalid minimap source count" + label);
        normal.Count = 6;

        // Simulate a top → bottom → original round trip without invoking the client.
        normal.Entries[3] = default;
        front.Entries[0] = &map;
        front.Entries[1] = &raised;
        map.Flags198 = 3u << 16;
        check(MinimapPlacement(layers, target, 3, true, out _, out _, out done) && done,
            "other elevated siblings must not trigger endless reordering" + label);
        map.DrawOrderIndex = 270;
        raised.DrawOrderIndex = 300;
        raised.Alpha = 255;
        raised.Flags1A1 = 1;
        raised.AppliedVisibilityState = raised.VisibilityState =
            AtkUnitBaseVisibilityState.Show | AtkUnitBaseVisibilityState.TransitionComplete;
        "_PartyList\0"u8.CopyTo(raised.Name);
        check(MinimapPlacement(layers, target, 3, true, out _, out var lift, out done) && !done &&
            lift.Before.Id == raised.Id && lift.After == default, "top choice checks same-layer HUD draws too" + label);
        raised.DrawOrderIndex = 260;
        front.Entries[0] = &raised;
        front.Entries[1] = &map;
        check(MinimapPlacement(layers, target, 3, true, out _, out _, out done) && done,
            "an invalid trailing slot does not displace a topmost minimap" + label);
        check(MinimapPlacement(layers, target, 3, false, out var lowered, out bottom, out done) &&
            !done && lowered.OriginalPlace.Layer == 3 && lowered.DestinationDepth == floor &&
            bottom.Before == default && bottom.After.Id == gauge.Id,
            "lower the same minimap from its temporary front layer" + label);
        var owned = saved with { DestinationDepth = lowered.DestinationDepth };
        front.Entries[1] = default;
        back.Entries[4] = &map;
        map.Flags198 = floor << 16;
        check(!FirstOnFloor(layers, target, floor), "displaced minimap triggers a full check" + label);
        check(MinimapPlacement(layers, target, floor, false, out _, out bottom, out done) && !done &&
            bottom.After.Id == gauge.Id && bottom.Before == default, "last layer alone is not first position" + label);
        back.Entries[4] = &gauge;
        back.Entries[0] = &map;
        check(FirstOnFloor(layers, target, floor) && !FirstOnFloor(layers, target, 4) &&
            !FirstOnFloor(layers, target with { Id = 2 }, floor) &&
            !FirstOnFloor(layers, target with { Address = (nint)(&raised) }, floor),
            "fast path validates depth, address and live minimap ID" + label);
        back.Count = 257;
        check(!FirstOnFloor(layers, target, floor), "an invalid list cannot confirm the floor" + label);
        back.Count = 6;
        back.Entries[0] = default;
        back.Entries[1] = &map;
        check(!FirstOnFloor(layers, target, floor) &&
            MinimapPlacement(layers, target, floor, false, out _, out _, out done) && done,
            "a transient head slot falls back to validation without moving the minimap" + label);
        back.Entries[1] = default;
        back.Entries[0] = &map;
        check(MinimapPlacement(layers, target, floor, false, out _, out _, out done) && done,
            "already in the first slot of the final list" + label);
        map.DrawOrderIndex = 0;
        gauge.Alpha = 255;
        gauge.Flags1A1 = 1;
        gauge.AppliedVisibilityState = gauge.VisibilityState =
            AtkUnitBaseVisibilityState.Show | AtkUnitBaseVisibilityState.TransitionComplete;
        gauge.DrawOrderIndex = 1;
        check(InspectFloor(layers, &map).Later == 2, "visibility audit includes a gauge and the foreground" + label);
        map.DrawOrderIndex = 7;
        check(InspectFloor(layers, &map).Earlier == 1, "audit reports an earlier gauge without raising the map" + label);
        gauge.DrawOrderIndex = ushort.MaxValue;
        check(InspectFloor(layers, &map).Unknown == 1, "invalid draw order is reported separately" + label);
        map.DrawOrderIndex = 0;
        // At a zone transition the old plugin may be unable to restore before
        // unload. A new load must recover only the same live minimap.
        var packed = PackMinimap(owned, 31);
        var resumed = ResumeMinimap(layers, target, floor, 31, packed, false);
        check(resumed == owned && MinimapRestore(layers, resumed!, out var restored) && restored == saved.OriginalPlace,
            "hot reload while fading preserves the original ordinary layer and neighbors" + label);
        check(ResumeMinimap(layers, target, floor, 33, packed, false) == null &&
            ResumeMinimap(layers, target with { Id = 11 }, floor, 31, packed, true) == null &&
            ResumeMinimap(layers, target, floor, 31, [], true) == null &&
            ResumeMinimap(layers, target, floor, 31, null, false) == null,
            "never adopt a stale parent, another addon, invalid hand-off or unowned original" + label);
        var legacy = ResumeMinimap(layers, target, floor, 31, null, true);
        check(legacy != null && MinimapRestore(layers, legacy, out var fallback) &&
            fallback == new Place(4, default, default), "pre-upgrade depth restored without guessing sibling IDs" + label);

        for (int k = 5; k < floor; k++)
        {
            ref var intermediate = ref layers[k - offset];
            back.Entries[0] = default;
            intermediate.Entries[0] = &map;
            intermediate.Count = 1;
            map.Flags198 = (uint)k << 16;
            check(MinimapPlacement(layers, target, (uint)k, false, out _, out var last, out done) && !done &&
                last.Layer == floor && last.After.Id == gauge2.Id, "no intermediate depth counts as bottom " + k + label);
            if (k is 5 or 6)
            {
                var old = saved with { DestinationDepth = (uint)k };
                check(ResumeMinimap(layers, target, (uint)k, 31, PackMinimap(old, 31), false) == old,
                    "recover prior minimap release across hot reload" + label);
            }
            intermediate.Entries[0] = default;
            intermediate.Count = 0;
        }
        back.Entries[0] = &map;
        map.Flags198 = floor << 16;
        check(MinimapRestore(layers, owned, out var restore) && restore == saved.OriginalPlace &&
            restore.Layer == 4 && restore.Before.Id == hud.Id && restore.After.Id == after.Id,
            "restoring the minimap after two moves uses its initial native neighbors" + label);
        replacement.Id = hud.Id;
        replacement.Flags198 = 4u << 16;
        normal.Entries[0] = &replacement;
        check(MinimapRestore(layers, owned, out restore) && restore.Before == default && restore.After.Id == after.Id,
            "ignore a recycled original minimap neighbor and retain its surviving sibling" + label);
        normal.Count = 256;
        check(!MinimapRestore(layers, owned, out _), "reject a full original layer during restore" + label);
        normal.Count = 6;
        check(!MinimapRestore(layers, saved, out _), "reject a stale saved destination depth" + label);
        map.Id++;
        check(!MinimapRestore(layers, owned, out _), "refuse to restore a replaced minimap" + label);
    }

    private static void CheckPanelLayers(Action<bool, string> check, int firstDepth)
    {
        var storage = new AtkUnitManager[1];
        var layers = storage[0].DepthLayers;
        ref var normal = ref layers[4 - firstDepth];
        ref var raised = ref layers[5 - firstDepth];
        AtkUnitBase quick = default, chat = default, sibling = default;
        quick.Id = 21;
        chat.Id = 22;
        sibling.Id = 23;
        quick.Flags198 = chat.Flags198 = 4u << 16;
        sibling.Flags198 = 5u << 16;
        "QuickPanel\0"u8.CopyTo(quick.Name);
        "ChatLog\0"u8.CopyTo(chat.Name);
        var panel = new Unit((nint)(&quick), quick.Id);
        normal.Entries[0] = &chat;
        normal.Entries[1] = &quick;
        normal.Count = 2;

        var label = $" (base {firstDepth})";
        check(CanChangeLayer(layers, panel, 4, 5), "Panel can enter vacant layer 5" + label);
        check(!CanChangeLayer(layers, new Unit(0, panel.Id), 4, 5) &&
            !CanChangeLayer(layers, new Unit(panel.Address, 0), 4, 5), "Reject null addresses or missing IDs" + label);
        check(!CanChangeLayer(layers, panel, 4, 4) && !CanChangeLayer(layers, panel, 4, 12) &&
            !CanChangeLayer(layers, panel, 4, 3), "No same-layer, system-layer or lower-layer requests" + label);
        check(!CanChangeLayer(layers, panel, 5, 4), "No restore before a successful raise" + label);
        check(!CanChangeLayer(layers[..(5 - firstDepth)], panel, 4, 5), "Destination index unavailable" + label);
        check(!CanChangeLayer(layers, new Unit(panel.Address, chat.Id), 4, 5),
            "Matching address with another ID is insufficient" + label);
        check(!CanChangeLayer(layers, new Unit((nint)(&chat), panel.Id), 4, 5),
            "Matching ID with another address is insufficient" + label);
        quick.Flags198 = 3u << 16;
        check(!CanChangeLayer(layers, panel, 4, 5), "Panel depth does not match the source list" + label);
        quick.Flags198 = 4u << 16;
        normal.Count = 1;
        check(!CanChangeLayer(layers, panel, 4, 5), "Stale source entry outside count is ignored" + label);
        normal.Count = 257;
        check(!CanChangeLayer(layers, panel, 4, 5), "Invalid source count" + label);
        normal.Count = 2;
        normal.Entries[0] = &quick;
        check(!CanChangeLayer(layers, panel, 4, 5), "Ambiguous duplicate in source" + label);
        normal.Entries[0] = &chat;
        raised.Count = 1;
        check(!CanChangeLayer(layers, panel, 4, 5), "Incomplete destination entry" + label);
        raised.Entries[0] = &quick;
        check(!CanChangeLayer(layers, panel, 4, 5), "Panel present in both lists" + label);
        raised.Entries[0] = &sibling;
        check(CanChangeLayer(layers, panel, 4, 5), "Destination may contain another unit" + label);
        raised.Count = 256;
        check(!CanChangeLayer(layers, panel, 4, 5), "Destination at capacity" + label);
        raised.Count = 257;
        check(!CanChangeLayer(layers, panel, 4, 5), "Invalid destination count" + label);

        normal.Count = 1;
        raised.Entries[1] = &quick;
        raised.Count = 2;
        quick.Flags198 = 5u << 16;
        check(CanChangeLayer(layers, panel, 5, 4), "A verified panel may return to layer 4" + label);
        check(!CanChangeLayer(layers, panel, 5, 6) && !CanChangeLayer(layers, panel, 4, 5),
            "No second layer raise" + label);
        normal.Count = 2;
        check(!CanChangeLayer(layers, panel, 5, 4), "Skip restore if panel also appears at depth 4" + label);
        normal.Count = 256;
        check(!CanChangeLayer(layers, panel, 5, 4), "No space for a restore" + label);
    }
}
#endif
