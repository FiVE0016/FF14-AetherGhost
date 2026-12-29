using System.Numerics;
using Dalamud.Bindings.ImGui;
using static LocalToolkit.WinMan.GhostUi;

namespace LocalToolkit.WinMan;

internal sealed partial class WindowManagerModule
{
    private readonly OverviewArt? art;
    private readonly OverviewActions? overviewActions;
    private readonly OverviewStatus? overviewStatus;
    private readonly NavigationManager? navigation;
    private static readonly OverviewStatus.Snapshot Waiting = new();
    private OverviewStatus.Snapshot Player => overviewStatus?.Current ?? Waiting;
    private bool welcomePending, manualWelcome;
    private long welcomeStart;
    private string? appearanceError;
    private int? previewTransparency;
    private int previewFrame;
    private int CurrentTransparency => previewTransparency is { } value && ImGui.GetFrameCount() - previewFrame <= 1
        ? value : preferences?.Current.UiTransparency ?? LocalToolkit.Configuration.DefaultTransparency;

    private static readonly (ToolPage? Page, int Icon)[] Menu = BuildMenu();

    private static (ToolPage? Page, int Icon)[] BuildMenu()
    {
        // Page and icon IDs remain stable. The rail and compact picker share one display order.
        (ToolPage? Page, int Icon)[] menu =
        [
            (ToolPage.Overview, 0), (null, 1), (ToolPage.Combat, 3),
            (ToolPage.Support, 4), (ToolPage.Mobility, 5), (ToolPage.Windows, 6),
            (ToolPage.Input, 24), (ToolPage.Items, 7), (ToolPage.WorldVisit, 25),
            (ToolPage.Plugins, 17), (ToolPage.Languages, 8), (ToolPage.HostSettings, 12),
            (ToolPage.Maintenance, 10), (ToolPage.Manual, 11),
        ];
        Array.Sort(menu, static (a, b) => PinyinOrder.Compare(MenuTitle(a.Page), MenuTitle(b.Page)));
        return menu;
    }

    internal static string MenuTitle(ToolPage? item) => item switch
    {
        null => "我的收藏",
        ToolPage.Overview => "运行总览",
        ToolPage.Combat => "PvE 战斗",
        ToolPage.Support => "治疗与支援",
        ToolPage.Mobility => "移动与寻路",
        ToolPage.WorldVisit => QuickWorldVisit.Title,
        ToolPage.Windows => "窗口管理",
        ToolPage.Input => InputSettingsPage.Title,
        ToolPage.Items => "道具与收纳",
        ToolPage.Languages => "插件汉化",
        ToolPage.Plugins => "插件中心",
        ToolPage.HostSettings => "卫月设置",
        ToolPage.Maintenance => "诊断与维护",
        ToolPage.Manual => "使用说明",
        _ => throw new ArgumentOutOfRangeException(nameof(item)),
    };

    private static string? MenuGroup(ToolPage? item) => item switch
    {
        ToolPage.Combat or ToolPage.Support or ToolPage.Mobility => "战斗辅助",
        ToolPage.Windows or ToolPage.Input or ToolPage.Items or ToolPage.WorldVisit => "界面与工具",
        ToolPage.Plugins or ToolPage.Languages or ToolPage.HostSettings or ToolPage.Maintenance or ToolPage.Manual => "插件与系统",
        _ => null,
    };

    private static void MenuHint(ToolPage? item)
    {
        if (ImGui.IsItemHovered() && MenuGroup(item) is { } group)
            ImGui.SetTooltip($"{group} · {MenuTitle(item)}");
    }

    private static void DrawWorldIcon(Vector2 center, float f, uint color)
    {
        var draw = ImGui.GetWindowDrawList();
        var r = f * .51f;
        var pen = Math.Max(1, f * .073f);
        draw.AddCircle(center, r, color, 24, pen);
        draw.AddLine(center - new Vector2(r, 0), center + new Vector2(r, 0), color, pen);
        var top = center - new Vector2(0, r);
        var bottom = center + new Vector2(0, r);
        var side = new Vector2(r * .58f, 0);
        draw.AddBezierCubic(top, top - side, bottom - side, bottom, color, pen, 12);
        draw.AddBezierCubic(top, top + side, bottom + side, bottom, color, pen, 12);
    }

    private void SelectMenu(ToolPage? item)
    {
        Navigate(item ?? page);
        favorites = !item.HasValue;
    }

    private bool DrawWelcome()
    {
        if (!welcomePending || art == null) return false;
        var now = Environment.TickCount64;
        if (welcomeStart == 0) welcomeStart = now;
        var avatar = Player;
        var elapsed = now - welcomeStart;
        // This transition occupies only our own window. Never delay the framework or other plugins.
        if ((!manualWelcome && (avatar.InCombat || avatar.IsPvp)) || elapsed >= (manualWelcome ? 6000 : 1650))
        {
            welcomePending = false;
            return false;
        }
        var screen = art.Welcome;
        if (screen == null && elapsed > 450) { welcomePending = false; return false; }
        var area = Vector2.Max(Vector2.One, ImGui.GetContentRegionAvail());
        var origin = ImGui.GetCursorScreenPos();
        if (Hit("##skipWelcome", area)) { welcomePending = false; return true; }
        var d = ImGui.GetWindowDrawList();
        if (screen == null)
        {
            Label(origin + new Vector2(area.X * .37f, area.Y * .5f), "AETHER GHOST", Ice, area.X * .63f);
            return true;
        }
        var scale = Math.Min(area.X / 1600, area.Y / 900);
        var size = new Vector2(1600, 900) * scale;
        var p = origin + (area - size) * .5f;
        d.AddImageRounded(screen.Handle, p, p + size, Vector2.Zero, Vector2.One, BannerTint, Em * .55f);
        var progress = Math.Clamp(elapsed / (manualWelcome ? 6000f : 1650f), 0f, 1f);
        var l = p + new Vector2(554, 791) * scale;
        var r = p + new Vector2(1046, 791) * scale;
        d.AddLine(l, r, Line, 2);
        d.AddLine(l, Vector2.Lerp(l, r, progress), Ice, 2);
        d.AddCircleFilled(Vector2.Lerp(l, r, progress), 4 * scale, White);
        var caption = "点击跳过";
        Label(p + new Vector2(800 * scale - ImGui.CalcTextSize(caption).X * .5f, 754 * scale),
            caption, Text, size.X * .4f);
        Label(p + new Vector2(58, 846) * scale, "守护者   " + avatar.Name, White, size.X * .65f);
        Label(p + new Vector2(1290, 846) * scale, "v" + DisplayVersion, Muted, size.X * .19f);
        return true;
    }

    private void DrawRail()
    {
        var tight = ImGui.GetContentRegionAvail().Y < 41 * Em;
        if (tight) ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, Em * .16f));
        try { DrawRailEntries(); }
        finally { if (tight) ImGui.PopStyleVar(); }
    }

    private void DrawRailEntries()
    {
        var f = Em;
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        var top = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        if (art?.Brand is { } brand)
        {
            var w = width * .94f;
            var p = top + new Vector2((width - w) * .5f, .15f * f);
            draw.AddImage(brand.Handle, p, p + new Vector2(w, w * brand.Height / brand.Width), LogoTint);
            ImGui.Dummy(new Vector2(width, w * brand.Height / brand.Width + .38f * f));
        }
        else ImGui.TextColored(ToolboxUi.Accent, "AETHER GHOST");
        ImGui.Separator();
        SectionLine("功能导航", false);
        var reserved = f * 4.4f + ImGui.GetFrameHeight() + (Menu.Length + 4) * ImGui.GetStyle().ItemSpacing.Y;
        var slot = Math.Clamp((ImGui.GetContentRegionAvail().Y - reserved) / Menu.Length, f * 1.52f, f * 3.05f);
        var number = 0;
        foreach (var (item, icon) in Menu)
        {
            var active = string.IsNullOrWhiteSpace(search) && (favorites ? !item.HasValue : item == page);
            var title = MenuTitle(item);
            var p = ImGui.GetCursorScreenPos();
            var size = new Vector2(width, slot);
            if (Hit("##nav" + icon, size)) SelectMenu(item);
            MenuHint(item);
            var cy = p.Y + slot * .5f;
            if (active || ImGui.IsItemHovered() || ImGui.IsItemFocused())
                draw.AddRectFilled(p, p + size, ToolboxUi.Backdrop(active ? 0xBD623F10 : Light), .25f * f);
            if (active)
            {
                draw.AddRectFilled(new(p.X, cy - slot * .31f), new(p.X + f * .17f, cy + slot * .31f), Ice, 2);

            }
            if (item == ToolPage.Input)
                InputSettingsPage.DrawIcon(new(p.X + f, cy), f * 1.13f, active ? Ice : Text);
            else if (item == ToolPage.WorldVisit)
                DrawWorldIcon(new(p.X + f, cy), f, active ? Ice : Text);
            else art?.Symbol(icon, new(p.X + f, cy), f * 1.13f, active ? Ice : Text);
            var index = (++number).ToString("00");
            var x = width - .6f * f - ImGui.CalcTextSize(index).X;
            var show = x > ImGui.CalcTextSize(title).X + f * 2.9f;
            Label(new(p.X + f * 2.12f, cy), title, active ? White : Text, (show ? x : width) - f * 2.54f);
            if (show) Label(new(p.X + x, cy), index, active ? Ice : Muted, width - x);
        }
        ImGui.Separator();
        DrawHideAll();
        var slack = ImGui.GetContentRegionAvail().Y - f * 3.7f;
        if (slack > 0) ImGui.Dummy(new Vector2(1, slack));
        var here = ImGui.GetCursorScreenPos();
        var box = new Vector2(width, f * 3.2f);
        ImGui.Dummy(box);
        Surface(here, box);
        var center = here + new Vector2(1.26f, 1.6f) * f;
        draw.AddCircle(center, f * .86f, Edge);
        draw.AddQuadFilled(center - new Vector2(0, .57f * f), center + new Vector2(f * .34f, 0),
            center + new Vector2(0, .65f * f), center - new Vector2(f * .34f, 0), Ice);
        var name = Player.Name;
        Label(here + new Vector2(2.56f, .84f) * f, "守护者", Muted, width - f * 2.66f);
        Label(here + new Vector2(2.56f, 2.1f) * f, name, White, width - f * 2.66f);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(name);
    }

    private void DrawHideAll()
    {
        if (ImGui.SmallButton("隐藏全部")) commands.ProcessCommand("/xlui hide");
        ToolboxHelp.Inline(WindowHelpTopics.ToggleAll);
    }

    private void DrawCompactNav()
    {
        var w = ImGui.GetContentRegionAvail().X;
        if (w > Em * 23 && art?.Brand is { } brand)
        {
            var size = new Vector2(Em * 5.95f, Em * 5.95f * brand.Height / brand.Width);
            var top = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddImage(brand.Handle, top, top + size, LogoTint);
            ImGui.Dummy(size);
            ImGui.SameLine();
        }
        ImGui.SetNextItemWidth(Math.Clamp(w * .30f, Em * 6, Em * 10));
        if (ImGui.BeginCombo("##sections", MenuTitle(favorites ? null : page), ImGuiComboFlags.HeightLarge))
        {
            try
            {
                foreach (var (item, _) in Menu)
                {
                    var selected = favorites ? !item.HasValue : page == item;
                    if (ImGui.Selectable(MenuTitle(item), selected)) SelectMenu(item);
                    if (selected) ImGui.SetItemDefaultFocus();
                    MenuHint(item);
                }
            }
            finally { ImGui.EndCombo(); }
        }
        ToolboxHelp.SameLineIfFits(Em * 7);
        DrawHideAll();
        if (w > Em * 21)
        {
            ImGui.SameLine();
            var row = ImGui.GetContentRegionAvail().X;
            if (row > 1)
            {
                var name = Player.Name;
                var start = ImGui.GetCursorScreenPos();
                var line = ImGui.GetFrameHeight();
                ImGui.Dummy(new Vector2(row, line));
                Label(start + new Vector2(0, line * .5f), name, Text, row);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(name);
            }
        }
    }

    private void DrawSearchBar(bool rail)
    {
        var w = ImGui.GetContentRegionAvail().X;
        var back = favorites || search.Length > 0 || trail is { Count: > 0 };
        if (rail && w > Em * 34)
        {
            var state = Player;
            var f = Em;
            var p = ImGui.GetCursorScreenPos();
            var h = ImGui.GetFrameHeight();
            var span = MathF.Max(f * 9, w - f * 29);
            ImGui.Dummy(new Vector2(span - ImGui.GetStyle().ItemSpacing.X, h));
            var mid = p.Y + h * .5f;
            if (state.LoggedIn)
            {
                art?.Job(state.JobId, state.JobIcon, new(p.X + .72f * f, mid), 1.4f * f);
                Label(new(p.X + 1.85f * f, mid), state.Job, White, span - 2.25f * f);
                var dx = f * 2.74f + ImGui.CalcTextSize(state.Job).X;
                if (span > dx + f * 5)
                {
                    var d = ImGui.GetWindowDrawList();
                    d.AddLine(new(p.X + dx, mid - .48f * f), new(p.X + dx, mid + .48f * f), Edge);
                    d.AddCircleFilled(new(p.X + dx + .93f * f, mid), .16f * f, state.InCombat ? Gold : Ice);
                    Label(new(p.X + dx + 1.48f * f, mid), state.InCombat ? "战斗中" : "非战斗", Text, span - dx - f * 1.6f);
                }
            }
            else Label(new(p.X, mid), "AETHER GHOST", Ice, span);
            ImGui.SameLine();
        }
        var avail = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(Math.Max(Em * 5, avail - Em * (back ? 7.4f : 4)));
        if (focusSearch)
        {
            ImGui.SetKeyboardFocusHere();
            focusSearch = false;
        }
        if (ImGui.InputTextWithHint(alternateSearch ? "##toolSearchAlt" : "##toolSearch", "搜功能、首字母或命令，回车直达", ref search, 128))
        {
            favorites = false;
            destination = null;
        }
        // The key accepting IME text must not also activate a destination.
        else if ((ImGui.IsItemActive() || ImGui.IsItemDeactivated()) &&
            (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)))
            OpenFirstResult();
        if (back)
        {
            ToolboxHelp.SameLineIfFits(Em * 3.3f);
            if (ImGui.Button(search.Length > 0 ? "清空" : "返回")) GoBack();
        }
        ToolboxHelp.SameLineIfFits(Em * 3.3f);
        if (ImGui.Button("外观") || openAppearance)
        {
            ImGui.OpenPopup("##appearance");
            openAppearance = false;
        }
        if (ImGui.BeginPopup("##appearance"))
        {
            try
            {
                ImGui.TextColored(ToolboxUi.Accent, "AETHER GHOST   v" + DisplayVersion);
                ImGui.Separator();
                if (preferences != null)
                {
                    DrawTransparency();
                    DrawMousePreference(true);
                    var enabled = preferences.Current.ShowWelcome;
                    if (ImGui.Checkbox("启动时显示欢迎页", ref enabled))
                        StoreAppearance(c => c.ShowWelcome = enabled);
                    ImGui.TextDisabled("战斗中和 PvP 场景自动跳过");
                    DrawMenuPreference();
                }
                if (ImGui.Button("预览欢迎页"))
                {
                    welcomePending = manualWelcome = true;
                    welcomeStart = 0;
                    ImGui.CloseCurrentPopup();
                }
            }
            finally { ImGui.EndPopup(); }
        }
        if (appearanceError != null) ImGui.TextWrapped(appearanceError);
    }

    private void DrawMousePreference(bool popup)
    {
        if (preferences == null) return;
        var through = preferences.Current.MouseClickThrough;
        if (ToolboxUi.Toggle("允许鼠标穿透到游戏", ref through) &&
            StoreAppearance(c => c.MouseClickThrough = through) && through && popup)
            ImGui.CloseCurrentPopup();
        ToolboxHelp.Inline(WindowHelpTopics.MouseClickThrough);
        ImGui.TextWrapped($"穿透时按住 {preferences.Current.InteractKey.Label} 操作窗口，/windowfix mouse 关闭穿透");
        if (!WindowMouse.Supported) ImGui.TextWrapped("当前卫月无法拦截下层游戏控件。");
    }

    private void DrawTransparency()
    {
        var opacity = CurrentTransparency;
        ImGui.TextUnformatted("界面透明度");
        ImGui.SetNextItemWidth(Em * 12);
        if (ImGui.SliderInt("##uiTransparency", ref opacity, 5, 85, "%d%%", ImGuiSliderFlags.AlwaysClamp))
            previewTransparency = opacity;
        if (ImGui.IsItemActive()) previewFrame = ImGui.GetFrameCount();
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            StoreAppearance(c => c.UiTransparency = opacity);
            previewTransparency = null;
        }
        ImGui.SameLine();
        if (ImGui.Button("恢复默认"))
        {
            previewTransparency = null;
            StoreAppearance(c => c.UiTransparency = LocalToolkit.Configuration.DefaultTransparency);
        }
        ImGui.TextDisabled("数值越大背景越透明，松开保存");
        ImGui.Separator();
    }

    private bool StoreAppearance(Action<LocalToolkit.Configuration> update)
    {
        if (preferences == null) return false;
        try
        {
            preferences.Update(update);
            appearanceError = null;
            return true;
        }
        catch (Exception ex)
        {
            appearanceError = "无法保存界面偏好，已保留原设置。";
            log?.Warning("保存界面偏好失败。{Error}", DiagnosticPrivacy.Error(ex));
            return false;
        }
    }

    private void GoToTopic(HelpTopic topic)
    {
        if (Array.Find(ToolLink.All, x => x.Topic == topic) is not { } link) return;
        Navigate(link.Page, link);
    }
}
