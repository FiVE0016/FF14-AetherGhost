using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace LocalToolkit;

internal sealed partial class QuickWorldVisit
{
    internal const string Title = "一键跨服";
    private string filter = "";
    private string saveIssue = "";
    private static string HubLabel(uint id) => id switch { 2 => "森都", 9 => "沙都", 8 => "海都", _ => "自动" };
    private string Name(uint id) => worlds.FirstOrDefault(w => w.Id == id).Name ?? "未知";
    internal IEnumerable<VisitWorld> Favorites => worlds.Where(w => prefs.Current.WorldFavorites?.Contains(w.Name) == true);

    private void Save(Action<Configuration> change)
    {
        try { prefs.Update(change); saveIssue = ""; }
        catch (Exception ex)
        {
            saveIssue = "未能保存跨服设置，原配置已保留。";
            log.Warning("[快速跨服] {Error}", DiagnosticPrivacy.Error(ex));
        }
    }

    internal void Draw()
    {
        var here = player.CurrentWorld.RowId;
        var home = player.HomeWorld.RowId;
        ImGui.TextColored(ToolboxUi.Accent, $"当前 · {Name(here)}    原服 · {Name(home)}");
        ToolboxHelp.Inline(ToolboxHelp.WorldVisit);
        if (navigation?.VisitNotice(panel: true) is { } notice)
            ImGui.TextWrapped($"同城可用 Navex 或 vnavmesh 步行。跨区直达所选水晶沿用旗标费用设置。其他交通需要 MTR。{notice}");
        ImGui.TextWrapped(status);
        if (saveIssue.Length > 0) ImGui.TextWrapped(saveIssue);
        if (!registered) ImGui.TextWrapped("跨服命令已被占用，仅可用本页面按钮。");
        if (Active)
        {
            if (ImGui.Button(submitted ? "停止观察排队" : "停止跨服行程")) Cancel();
            return;
        }
        ImGui.BeginDisabled(home == 0 || home == here);
        try { if (ImGui.Button("一键回原服")) Request("home"); }
        finally { ImGui.EndDisabled(); }
        ImGui.SameLine();
        var pref = prefs.Current.WorldVisitHub;
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 6);
        if (ImGui.BeginCombo("出发主城", HubLabel(pref)))
        {
            try
            {
                foreach (var id in new uint[] { 0, 8, 2, 9 })
                    if (ImGui.Selectable(HubLabel(id), pref == id)) Save(c => c.WorldVisitHub = id);
            }
            finally { ImGui.EndCombo(); }
        }
        ImGui.TextWrapped("自动识别 Daily 或原生选服界面。点击访问后自动选服和确认，途中可能产生传送费。");
        var detailed = prefs.Current.WorldVisitDiagnostics;
        if (ImGui.Checkbox("记录跨服诊断", ref detailed)) Save(c => c.WorldVisitDiagnostics = detailed);
        if (registered && ImGui.CollapsingHeader("拖到热键栏 · 回原服和收藏服务器"))
            HotbarPalette.DrawWorlds(prefs);

        ImGui.Spacing();
        var em = ImGui.GetFontSize();
        ImGui.SetNextItemWidth(MathF.Min(24 * em, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##worldSearch", "搜索服务器名称或编号", ref filter, 48);
        var (world, favorite) = ServerList(worlds, prefs.Current.WorldFavorites, filter, home, here);
        if (world.Id == 0) return;
        if (!favorite) Request(world.Name);
        else Save(c => { if (!c.WorldFavorites.Add(world.Name)) c.WorldFavorites.Remove(world.Name); });
    }

    // A server and both actions always occupy one cell. Additional screen
    // width creates more cells instead of stretching the space between controls.
    internal static int Columns(float available, float em) =>
        Math.Clamp((int)(available / (em * 21f)), 1, 6);

    private static (VisitWorld, bool) ServerList(VisitWorld[] available, HashSet<string>? saved,
        string query, uint home, uint here)
    {
        var em = ImGui.GetFontSize();
        var width = ImGui.GetContentRegionAvail().X;
        var columns = Columns(width, em);
        if (!ImGui.BeginTable("##visitCards", columns, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV |
                ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings,
                new Vector2(MathF.Min(width, columns * 24f * em), 0))) return default;
        (VisitWorld, bool) clicked = default;
        var count = 0;
        try
        {
            foreach (var w in available.OrderByDescending(x => saved?.Contains(x.Name) == true))
            {
                if (!w.Name.Contains(query, StringComparison.OrdinalIgnoreCase) && !w.Id.ToString().Contains(query)) continue;
                count++;
                if (!ImGui.TableNextColumn()) continue;
                ImGui.PushID((int)w.Id);
                ImGui.BeginGroup();
                try
                {
                    var label = w.Name + (w.Id == home ? " · 原服" : "");
                    var star = saved?.Contains(w.Name) == true;
                    var cell = ImGui.GetContentRegionAvail().X;
                    var gap = ImGui.GetStyle().ItemSpacing.X;
                    var favoriteWidth = MathF.Max(5.5f * em, ImGui.CalcTextSize("取消收藏").X + 2 * ImGui.GetStyle().FramePadding.X);
                    var visitWidth = MathF.Max(3.5f * em, ImGui.CalcTextSize("访问").X + 2 * ImGui.GetStyle().FramePadding.X);
                    var actions = favoriteWidth + gap + visitWidth;
                    var nameWidth = MathF.Min(10 * em, cell - actions - gap);
                    var sameLine = nameWidth >= ImGui.CalcTextSize(label).X;
                    var x = ImGui.GetCursorPosX();
                    if (sameLine) ImGui.AlignTextToFramePadding();
                    if (w.Id == here || star) ImGui.TextColored(ToolboxUi.Accent, label);
                    else ImGui.TextUnformatted(label);
                    if (sameLine)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(x + nameWidth + gap);
                    }
                    if (ImGui.Button(star ? "取消收藏" : "收藏", new Vector2(favoriteWidth, 0))) clicked = (w, true);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip((star ? "取消收藏 " : "收藏 ") + w.Name);
                    if (cell >= actions) ImGui.SameLine();
                    if (w.Id == here)
                    {
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextColored(ToolboxUi.Accent, "当前");
                    }
                    else
                    {
                        if (ImGui.Button("访问", new Vector2(visitWidth, 0))) clicked = (w, false);
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("访问 " + w.Name);
                    }
                }
                finally { ImGui.EndGroup(); ImGui.PopID(); }
            }
        }
        finally { ImGui.EndTable(); }
        if (count == 0) ImGui.TextDisabled("没有匹配的服务器。");
        return clicked;
    }
}
