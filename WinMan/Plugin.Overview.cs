using System.Numerics;
using Dalamud.Bindings.ImGui;
using static LocalToolkit.WinMan.GhostUi;

namespace LocalToolkit.WinMan;

internal sealed partial class WindowManagerModule
{
    private OverviewActions.Item[]? shownCards;
    private string[]? lastCardIds;
    private OverviewActions? lastModel;
    private List<string>? editCards;
    private string? actionError;
    private bool expandEvents;

    private void DrawOverview()
    {
        var f = Em;
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        DrawPlayerPanel(width);
        if (DrawRelated("总览")) return;
        if (overviewActions is { } actions)
        {
            var saved = preferences?.Current.OverviewTools;
            if (shownCards == null || lastModel != actions || !ReferenceEquals(lastCardIds, saved))
            {
                shownCards = ResolveCards(actions.Items, saved);
                lastCardIds = saved;
                lastModel = actions;
            }

            DrawCardEditor(actions.Items, shownCards, width);
            var gap = ImGui.GetStyle().ItemSpacing.X;
            var columns = width >= 48 * f ? 3 : width >= 24.6f * f ? 2 : 1;
            var cell = new Vector2(Math.Max(1, (width - (columns - 1) * gap) / columns), f * (width < 42 * f ? 4.2f : 5.1f));
            for (var i = 0; i < shownCards.Length; ++i)
            {
                if (i % columns != 0) ImGui.SameLine(0, gap);
                DrawCard(shownCards[i], cell);
            }
            if (actionError != null) ImGui.TextWrapped(actionError);
        }
        DrawStatusPanels(width);
        ImGui.Separator();
        ImGui.TextDisabled("/windowfix");
        if (width > f * 14)
        {
            var version = "v" + DisplayVersion;
            ImGui.SameLine(Math.Max(f * 7, width - ImGui.CalcTextSize(version).X));
            ImGui.TextDisabled(version);
        }
    }

    private void DrawPlayerPanel(float width)
    {
        var state = Player;
        var f = Em;
        var p = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var h = Math.Clamp(width * .216f, 6.4f * f, 13.6f * f);
        var linksHeight = width >= f * 33 ? f * 2.85f : f * 4.7f;
        var size = new Vector2(width, h + linksHeight);
        ImGui.Dummy(new Vector2(width, h));
        Surface(p, size);
        var compact = width < f * 31;
        var imageWidth = Math.Min(h * 2, width * (compact ? .47f : .54f));
        if (art?.Hero is { } hero)
        {
            // Fit uniformly, with breathing room around all four tips on compact windows.
            var height = imageWidth * hero.Height / hero.Width;
            var a = p + new Vector2(width - imageWidth, (h - height) * .5f);
            draw.AddRectFilledMultiColor(new(a.X - imageWidth * .32f, a.Y), a + new Vector2(1, height),
                0x001C0D04, 0xB01C0D04, 0xB01C0D04, 0x001C0D04);
            draw.AddImageRounded(hero.Handle, a, a + new Vector2(imageWidth, height),
                Vector2.Zero, Vector2.One, BannerTint, f * .52f);
            draw.AddRectFilledMultiColor(a, a + new Vector2(imageWidth * .153f, height), 0xB01C0D04, 0x001C0D04, 0x001C0D04, 0xB01C0D04);
        }
        var badge = !compact && width > f * 36;
        var offset = f * 1.05f;
        if (badge)
        {
            var r = h * .254f;
            var center = p + new Vector2(r + h * .19f, h * .5f);
            draw.AddCircleFilled(center, r, 0x88452B11);
            draw.AddCircle(center, r, 0xC39E7838);
            for (var i = 0; i < 48; ++i)
            {
                var a = i * MathF.Tau / 48;
                var v = new Vector2(MathF.Cos(a), MathF.Sin(a));
                draw.AddLine(center + v * (r * 1.07f), center + v * (r * (i % 4 == 0 ? 1.17f : 1.115f)), 0xB58A6837);
            }
            art?.Job(state.JobId, state.JobIcon, center, r * 1.56f);
            offset = center.X - p.X + r + f * 1.45f;
        }

        var labelX = p.X + offset;
        var space = Math.Max(f, width - imageWidth - offset);
        var summary = !state.LoggedIn ? state.Name : (state.InCombat ? "战斗中" : "非战斗") + (state.IsPvp ? "    |    PvP" : "    |    PvE");
        var statusColor = !state.LoggedIn ? Muted : state.InCombat ? Gold : Green;
        var statusY = p.Y + h * .256f;
        draw.AddCircleFilled(new(labelX + f * .2f, statusY), f * .19f, statusColor);
        Label(new(labelX + f * .72f, statusY), summary, statusColor, space - f * .3f, .85f);
        var centerY = p.Y + h * .497f;
        var jobSize = Math.Clamp((space - f * 3.2f) / Math.Max(f, ImGui.CalcTextSize(state.Job).X), 1f, compact ? 1.16f : 1.66f);
        Label(new(labelX, centerY), state.Job, White, space, jobSize);
        var delta = ImGui.CalcTextSize(state.Job).X * jobSize + f * .62f;
        if (state.LoggedIn && delta < space)
            Label(new(labelX + delta, centerY + .12f * f), "Lv. " + state.Level, Ice, space - delta + f * .45f, .9f);
        var areaY = p.Y + h * .755f;
        art?.Symbol(16, new(labelX + f * .45f, areaY), f, Muted);
        Label(new(labelX + f * 1.26f, areaY), state.Area, Text, space - f, .88f);
        if (ImGui.IsItemHovered() && state.LoggedIn)
            ImGui.SetTooltip($"{state.Name}   {state.Job} Lv. {state.Level}\n{state.Area}");

        var start = p + new Vector2(0, h);
        ImGui.SetCursorScreenPos(start);
        var manage = Hit("##pluginLinks", new Vector2(width, linksHeight));
        var hovered = ImGui.IsItemHovered() || ImGui.IsItemFocused();
        draw.AddLine(start, start + new Vector2(width, 0), Line);
        var small = linksHeight > f * 4;
        var y = start.Y + (small ? f * 1.18f : linksHeight * .5f);
        var bx = p.X + f * .88f;
        art?.Symbol(17, new(bx + f * .56f, y), f * 1.1f, Muted);
        Label(new(bx + f * 1.5f, y), "插件联动", Text, f * 4.7f, .9f);
        Label(new(p.X + width - f * 3.45f, y), "管理  ›", hovered ? White : Ice, f * 3.35f, .88f);
        var left = small ? bx : bx + f * 6.65f;
        if (small) y += f * 2.03f;
        var w = Math.Max(1, width - (left - p.X) - f * (small ? .55f : 3.9f));
        var compactLinks = w < 25 * f;
        var bossName = state.BossMod && state.Reborn ? "双版本" : state.Reborn ? (compactLinks ? "BMR" : "BossMod Reborn") : "BossMod";
        void Link(float pos, float span, string caption, bool loaded, bool conflict = false)
        {
            var x = left + w * pos;
            var light = !state.PluginsKnown ? Muted : conflict ? Gold : loaded ? Green : Inactive;
            draw.AddCircleFilled(new(x + f * .2f, y), f * .2f, light);
            Label(new(x + f * .75f, y), caption, loaded ? White : Muted, Math.Max(1, w * span - f * .8f), .86f);
        }
        Link(0, .34f, bossName, state.BossMod || state.Reborn, state.BossMod && state.Reborn);
        Link(.34f, .30f, compactLinks ? "Wrath" : "WrathCombo", state.WrathCombo);
        Link(.64f, .36f, compactLinks ? "MTR" : "MappingTheRealm", state.MappingTheRealm);
        draw.AddRect(p, p + size, hovered ? Ice : Line, f * .55f);
        if (hovered)
        {
            static string Flag(bool loaded) => loaded ? "已加载" : "未加载";
            ImGui.SetTooltip(state.PluginsKnown
                ? $"BossMod {Flag(state.BossMod)}    BMR {Flag(state.Reborn)}\nWrathCombo {Flag(state.WrathCombo)}    MappingTheRealm {Flag(state.MappingTheRealm)}\n点击选择联动设置"
                : "暂时无法确认加载状态。点击选择联动设置。");
        }
        if (manage) ImGui.OpenPopup("##integrationMenu");
        if (ImGui.BeginPopup("##integrationMenu"))
        {
            try
            {
                if (ImGui.MenuItem("BossMod 联动与版本切换")) GoToTopic(ToolboxHelp.BossPvpTarget);
                if (ImGui.MenuItem("统一寻路管理")) GoToTopic(ToolboxHelp.Navigation);
                if (ImGui.MenuItem("插件中心")) Navigate(ToolPage.Plugins);
                if (ImGui.MenuItem("卫月设置")) Navigate(ToolPage.HostSettings);
            }
            finally { ImGui.EndPopup(); }
        }
    }

    private static OverviewActions.Item[] ResolveCards(OverviewActions.Item[] options, string[]? ids)
    {
        if (ids is { Length: > 0 })
        {
            var cards = new List<OverviewActions.Item>(6);
            foreach (var id in ids)
            {
                if (Array.Find(options, o => o.Id == id) is { } card && !cards.Contains(card)) cards.Add(card);
                if (cards.Count == 6) break;
            }
            if (cards.Count != 0) return cards.ToArray();
        }
        return options.Take(6).ToArray();
    }

    private void DrawCardEditor(OverviewActions.Item[] options, OverviewActions.Item[] shown, float width)
    {
        var f = Em;
        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        var p = ImGui.GetCursorScreenPos();
        art?.Symbol(1, p + new Vector2(.58f * f, ImGui.GetFrameHeight() * .5f), f * 1.08f, Ice);
        ImGui.Dummy(new Vector2(1.33f * f, 1));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("常用功能");
        if (preferences == null) return;
        ImGui.SameLine(Math.Max(6.4f * f, width - f * 5.45f));
        if (ImGui.Button("编辑常用"))
        {
            editCards = shown.Select(x => x.Id).ToList();
            ImGui.OpenPopup("##editTools");
        }
        if (!ImGui.BeginPopup("##editTools")) return;
        try
        {
            if (editCards == null) { ImGui.CloseCurrentPopup(); return; }
            ImGui.TextColored(ToolboxUi.Accent, $"选择 1 至 6 项    {editCards.Count}/6");
            ImGui.TextDisabled("按勾选顺序排列，取消后重选可移至末尾。");
            ImGui.Separator();
            foreach (var option in options)
            {
                var rank = editCards.IndexOf(option.Id);
                var selected = rank >= 0;
                ImGui.BeginDisabled(!selected && editCards.Count >= 6);
                try
                {
                    var caption = selected ? $"{rank + 1}   {option.Title}" : option.Title;
                    if (ImGui.Checkbox(caption + "###" + option.Id, ref selected))
                    {
                        if (selected) editCards.Add(option.Id);
                        else editCards.Remove(option.Id);
                    }
                }
                finally { ImGui.EndDisabled(); }
            }
            ImGui.Separator();
            if (ImGui.Button("恢复默认")) editCards = options.Take(6).Select(x => x.Id).ToList();
            ImGui.SameLine();
            if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            ImGui.BeginDisabled(editCards.Count == 0);
            try
            {
                if (ImGui.Button("保存") && StoreAppearance(c => c.OverviewTools = editCards.ToArray()))
                    ImGui.CloseCurrentPopup();
            }
            finally { ImGui.EndDisabled(); }
            if (appearanceError != null) ImGui.TextWrapped(appearanceError);
        }
        finally { ImGui.EndPopup(); }
    }

    private void DrawCard(OverviewActions.Item item, Vector2 size)
    {
        var f = Em;
        var p = ImGui.GetCursorScreenPos();
        var toggle = Math.Min(f * 3.25f, size.X * .25f);
        var available = item.Available;
        var needsDredgen = !available && item.Topic == null;
        var missing = needsDredgen ? PluginNotice.PanelMissing(pi, PluginNeed.Dredgen) : null;
        var on = item.Enabled;
        ImGui.PushID(item.Id);
        ImGui.BeginGroup();
        try
        {
            var openDetails = Hit("##details", new Vector2(size.X - toggle, size.Y));
            var hover = ImGui.IsItemHovered() || ImGui.IsItemFocused();
            if (hover) ImGui.SetTooltip(missing ?? $"{item.Title}   ·   点击查看设置\n{item.Description}");
            ImGui.SameLine(0, 0);
            ImGui.BeginDisabled(!available);
            bool clicked, overSwitch;
            try
            {
                clicked = Hit("##switch", new Vector2(toggle, size.Y));
                overSwitch = ImGui.IsItemHovered() || ImGui.IsItemFocused();
                if (overSwitch) ImGui.SetTooltip((on ? "关闭" : "开启") + item.Title);
            }
            finally { ImGui.EndDisabled(); }
            if (openDetails)
            {
                if (item.Topic is { } topic) GoToTopic(topic);
                else OpenDredgen(item.Id);
            }
            if (clicked && available)
            {
                try
                {
                    item.Toggle();
                    on = item.Enabled;
                    actionError = null;
                    overviewStatus?.Record("开关", "请求切换" + item.Title);
                }
                catch (Exception ex)
                {
                    actionError = item.Title + "切换失败，请打开详细设置检查。";
                    log?.Warning("快捷开关切换失败。{Error}", DiagnosticPrivacy.Error(ex));
                }
            }
            var d = ImGui.GetWindowDrawList();
            Surface(p, size, hover ? Light : Panel, hover || overSwitch ? Edge : Line);
            var cy = p.Y + size.Y * .5f;
            var slim = size.X < f * 15.6f;
            var hasIcon = size.X >= f * 12;
            var textX = p.X + f * (hasIcon ? (slim ? 2.83f : 4.06f) : .64f);
            var span = size.X - toggle - (textX - p.X);
            if (hasIcon)
            {
                var center = new Vector2(p.X + f * (slim ? 1.43f : 2.1f), cy);
                if (item.Icon >= 0) art?.Glyph(item.Icon, center, f * (slim ? 2.48f : 3.43f));
                else art?.Symbol(item.Id switch { "stance" => 19, "attack" => 2, "sprint" => 9, _ => 3 }, center, f * 1.95f, Ice);
            }
            Label(new(textX, cy - .73f * f), item.Title, White, span, slim ? .86f : 1);
            var detail = available ? item.Description : missing == null ? "模块未就绪" :
                missing.Contains("下载") ? "请下载德瑞捷" : "请启用德瑞捷";
            if (slim && available && ImGui.CalcTextSize(detail).X * .78f > span)
                detail = on ? "已开启" : "已关闭";
            Label(new(textX, cy + .75f * f), detail, Muted, span, slim ? .78f : .81f);
            var right = p.X + size.X - f * .56f;
            var r = Math.Min(f * .58f, toggle * .2f);
            var pad = new Vector2(right - r * 3.85f, cy - r);
            d.AddRectFilled(pad, new(right, cy + r), !available ? Line : on ? Track : TrackOff, r);
            d.AddRect(pad, new(right, cy + r), overSwitch || on ? Ice : Inactive, r);
            d.AddCircleFilled(new(on ? right - r : pad.X + r, cy), r * .69f, on ? Knob : available ? Muted : Inactive);
        }
        finally { ImGui.EndGroup(); ImGui.PopID(); }
    }
}
