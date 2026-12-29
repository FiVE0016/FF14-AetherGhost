using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace LocalToolkit.WinMan;

internal sealed partial class WindowManagerModule
{
    private static readonly string DisplayVersion = typeof(WindowManagerModule).Assembly.GetName().Version?.ToString() ?? "";
    private readonly ToolboxPreferences? preferences;
    internal static readonly string[] WindowTabs = ["窗口与组合", "行为设置", "选项卡顺序", "界面层级"];
    // Keep persisted/tab routing IDs stable while displaying the new tab in pinyin order.
    private static readonly int[] WindowTabOrder = [0, 3, 1, 2];
    private ToolPage page = ToolPage.Overview;
    private int windowTab;
    private string search = "";
    private bool favorites;
    private ToolLink? destination;
    private string? favoriteError;
    private string? lastQuery;
    private HashSet<string>? lastFavorites;
    private ToolLink[] results = [];

    private void DrawSettings()
    {
        var focus = focusRequested;
        focusRequested = false;
        var visible = BeginSettingsWindow(ref open, focus, preferences?.Current.MouseClickThrough == true);
        try
        {
            if (!visible) return;
            var font = ImGui.GetFontSize();
            if (DrawWelcome()) return;
            var rail = ImGui.GetContentRegionAvail().X >= font * 44;
            if (rail)
            {
                ImGui.PushStyleColor(ImGuiCol.ChildBg, ToolboxUi.Rail);
                try
                {
                    var shown = ImGui.BeginChild("##navigation", new Vector2(font * 11.9f, 0), true);
                    try { if (shown) DrawRail(); }
                    finally { ImGui.EndChild(); }
                }
                finally { ImGui.PopStyleColor(); }
                ImGui.SameLine();
            }
            else DrawCompactNav();
            var body = ImGui.BeginChild("##body", Vector2.Zero, false);
            try
            {
                if (!body) return;
                DrawSearchBar(rail);
                if (commandNotice != null) ImGui.TextWrapped(commandNotice);
                if (favoriteError != null) ImGui.TextWrapped(favoriteError);
                var listing = favorites || !string.IsNullOrWhiteSpace(search);
                var id = listing ? "##find" : $"##page{(int)page}.{windowTab}";
                if (!listing && page == ToolPage.Manual) { ToolboxHelp.DrawManual(); return; }
                var home = !listing && page == ToolPage.Overview;
                ImGui.PushStyleColor(ImGuiCol.ChildBg, home ? Vector4.Zero : ToolboxUi.Surface);
                try
                {
                    var content = ImGui.BeginChild(id, Vector2.Zero, !home);
                    try
                    {
                        if (!content) return;
                        if (listing) DrawResults();
                        else DrawPage();
                    }
                    finally { ImGui.EndChild(); }
                }
                finally { ImGui.PopStyleColor(); }
            }
            finally { ImGui.EndChild(); }
        }
        finally { WindowMouse.Finish(); ImGui.End(); }
    }

    // Session-only trail. Store keys, not draw callbacks, plugin rows or live window references.
    private readonly record struct Location(ToolPage Page, string? Header, int Tab, CenterTab Center,
        bool Compatibility, bool Keys, string Query, bool Favorites, int HostGroup, string? HostFilter);
    private List<Location>? trail;
    private Dictionary<ToolPage, string>? selections;
    private string? Selected => selections?.GetValueOrDefault(page);

    private void Remember()
    {
        var here = new Location(page, Selected, windowTab, centerTab, showCompatibility,
            InputSettingsPage.ShowingKeys, search, favorites, hostGroup, hostFilter);
        trail ??= [];
        if (trail.Count > 0 && trail[^1] == here) return;
        if (trail.Count >= 24) trail.RemoveAt(0);
        trail.Add(here);
    }

    private void GoBack()
    {
        if (favorites || search.Length != 0)
        {
            favorites = false;
            alternateSearch = !alternateSearch;
            search = "";
            destination = null;
            return;
        }
        if (trail is not { Count: > 0 }) return;
        var last = trail[^1];
        trail.RemoveAt(trail.Count - 1);
        review = null;
        orderDrag.Reset();
        destination = null;
        page = last.Page;
        windowTab = last.Tab;
        favorites = last.Favorites;
        alternateSearch = !alternateSearch;
        search = last.Query;
        hostGroup = last.HostGroup;
        hostFilter = last.HostFilter ?? "";
        if (last.Header != null) (selections ??= [])[page] = last.Header;
        if (page == ToolPage.Input) InputSettingsPage.Select(last.Keys ? InputSettingsPage.Keys : InputSettingsPage.Hotbar);
        if (page == ToolPage.Plugins)
        {
            if (centerTab != last.Center) SelectCenterTab(last.Center);
            showCompatibility = last.Compatibility;
        }
    }

    private void Navigate(ToolPage next, ToolLink? link = null)
    {
        if (link != null) next = link.Page;
        if (next != page || favorites || search.Length > 0 || link != null) Remember();
        review = null;
        orderDrag.Reset();
        page = next;
        alternateSearch = !alternateSearch;
        search = "";
        favorites = false;
        destination = link;
        if (link?.Shortcut is { } shortcut)
        {
            OpenSearchShortcut(shortcut);
            return;
        }
        if (link?.Header != null) (selections ??= [])[page] = link.Header;
        if (next == ToolPage.Input) InputSettingsPage.Select(link?.Topic);
        if (link == null) return;
        if (next == ToolPage.Plugins)
        {
            SelectCenterTab(link.Topic == MaintenanceHelpTopics.Launcher ? CenterTab.Launcher :
                link.Topic == MaintenanceHelpTopics.Overlaps ? CenterTab.Health : CenterTab.Local);
            if (link.Topic == MaintenanceHelpTopics.Overlaps)
            {
                showCompatibility = false;
                overlapFilter = 0;
                overlapSearch = "";
                resetOverlapScroll = true;
            }
        }
        if (next == ToolPage.Windows) windowTab = link.WindowTab;
    }

    // Read existing favorites in place, even before the next preference save.
    private static bool IsFavorite(HashSet<string>? saved, HelpTopic topic) =>
        saved != null && (saved.Contains(topic.Title) || topic == ToolboxHelp.WorldVisit &&
            (saved.Contains("快速跨服") || saved.Contains("一键跨服")));

    private void DrawFavorite(HelpTopic topic)
    {
        if (preferences == null) return;
        var exists = IsFavorite(preferences.Current.FavoriteTools, topic);
        if (!ImGui.SmallButton(exists ? "取消收藏" : "收藏")) return;
        try
        {
            preferences.Update(c =>
            {
                if (topic == ToolboxHelp.WorldVisit)
                {
                    c.FavoriteTools.Remove("快速跨服");
                    c.FavoriteTools.Remove("一键跨服");
                }
                if (exists) c.FavoriteTools.Remove(topic.Title);
                else c.FavoriteTools.Add(topic.Title);
            });
            favoriteError = null;
        }
        catch (Exception ex)
        {
            favoriteError = "收藏未能保存，原设置已保留。";
            log.Warning("收藏保存失败。{Error}", DiagnosticPrivacy.Error(ex));
        }
    }

    private void DrawResults()
    {
        if (RefreshSearch()) ImGui.SetScrollY(0);
        ToolboxUi.Section((favorites ? "我的收藏" : "搜索结果") + $"   {results.Length} 项");
        foreach (var link in results)
        {
            ImGui.PushID(link.PathLabel);
            ImGui.PushID(link.Topic.Title);
            try
            {
                var shortcut = link.Shortcut != null;
                ImGui.TextColored(ToolboxUi.Accent, link.PathLabel);
                if (ImGui.Selectable(link.Topic.Title)) { Navigate(link.Page, link); return; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"前往「{link.Topic.Title}」");
                if (ImGui.SmallButton("前往设置")) { Navigate(link.Page, link); return; }
                if (!shortcut)
                {
                    ToolboxHelp.Inline(link.Topic);
                    ToolboxHelp.SameLineIfFits(ImGui.GetFontSize() * 5);
                    DrawFavorite(link.Topic);
                }
                ImGui.Separator();
            }
            finally { ImGui.PopID(); ImGui.PopID(); }
        }
        if (results.Length == 0) ImGui.TextWrapped(favorites
            ? "点击设置旁的问号或搜索功能，选择「收藏」即可加入这里。"
            : "没有找到相关功能。可以试试「治疗」「身位」或「寻路」。");
    }

    private void DrawPage()
    {
        var windowError = error ?? manager?.Error;
        var ready = windowError == null && manager?.Ready == true;
        if (destination is { } target)
        {
            ImGui.SetScrollY(0);
            ToolboxUi.Jump = target;
            destination = null;
        }
        if (windowError != null) ImGui.TextWrapped(windowError);
        if (page == ToolPage.Windows)
        {
            foreach (var i in WindowTabOrder)
            {
                if (i > 0) ToolboxHelp.SameLineIfFits(ImGui.CalcTextSize(WindowTabs[i]).X + 2 * ImGui.GetStyle().FramePadding.X);
                if (ToolboxUi.Tab(WindowTabs[i], i == windowTab) && windowTab != i)
                {
                    Remember();
                    windowTab = i;
                    orderDrag.Reset();
                }
            }
            ImGui.Separator();
            if (windowTab == 3) { DrawDirectoryPage(drawCombat); return; }
            if (DrawRelated(windowTab == 1 ? "窗口行为" : "窗口管理")) return;
            if (!ready) { ImGui.TextWrapped("等待窗口管理就绪，其他页面仍可使用。"); return; }
            if ((ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.DockingEnable) == 0)
                ImGui.TextWrapped("卫月原生停靠已关闭。仍可托管符合条件的窗口。");
            if ((ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0)
                ImGui.TextWrapped("跨屏窗口未生效。请确认卫月允许窗口移出游戏，且游戏使用窗口化或无边框模式。");
            if (windowTab == 0) { DrawGroups(); DrawCandidates(); }
            else if (windowTab == 1) DrawBehaviorColumn();
            else DrawOrderColumn();
            return;
        }
        switch (page)
        {
            case ToolPage.Overview: DrawOverview(); break;
            case ToolPage.Combat:
            case ToolPage.Support:
            case ToolPage.Mobility:
                DrawDirectoryPage(drawCombat);
                break;
            case ToolPage.WorldVisit:
                if (DrawRelated(QuickWorldVisit.Title)) return;
                if (navigation?.WorldVisit is { } visit) visit.Draw();
                else
                {
                    ImGui.TextWrapped("一键旅行未就绪，请查看卫月日志。");
                    ToolboxHelp.Inline(ToolboxHelp.WorldVisit);
                }
                break;
            case ToolPage.Input:
                if (DrawRelated("按键设置")) return;
                if (preferences != null) InputSettingsPage.Draw(preferences);
                else ImGui.TextWrapped("快捷键与热键栏设置尚未就绪。");
                break;
            case ToolPage.Items: DrawDirectoryPage(drawItems); break;
            case ToolPage.Languages: if (!DrawRelated("插件汉化")) drawTranslations?.Invoke(); break;
            case ToolPage.Plugins: if (!DrawRelated("插件中心")) DrawPluginCenter(); break;
            case ToolPage.HostSettings: if (!DrawRelated("卫月设置")) DrawHostSettings(); break;
            case ToolPage.Maintenance: DrawDirectoryPage(maintenance.Draw); break;
        }
    }
}
