using System.Numerics;
using Dalamud.Bindings.ImGui;
using static LocalToolkit.WinMan.GhostUi;

namespace LocalToolkit.WinMan;

internal sealed partial class WindowManagerModule
{
    private readonly OverlapMonitor? overlap;
    private bool showCompatibility;
    private int overlapFilter;
    private string overlapSearch = "";
    private bool resetOverlapScroll;
    private static readonly string[] OverlapTabs = ["同时开启", "条件重叠", "正常联动", "恢复记录", "待核实"];

    private static int Bucket(OverlapMonitor.Finding item) =>
        item.Backup != null ? 3 : !item.Verified ? 4 : (int)item.Rule.Kind;

    private bool DrawOverlapTab(PluginCenterIndex index)
    {
        var f = Em;
        if (ToolboxUi.Tab("重复功能", !showCompatibility)) showCompatibility = false;
        ToolboxHelp.Inline(MaintenanceHelpTopics.Overlaps);
        ToolboxHelp.SameLineIfFits(8 * f);
        if (ToolboxUi.Tab("插件兼容 " + index.Health.Length, showCompatibility)) showCompatibility = true;
        if (showCompatibility) return false;
        if (overlap == null) { ImGui.TextWrapped("正在等待插件配置服务。"); return true; }

        ToolboxHelp.SameLineIfFits(5 * f);
        if (ImGui.SmallButton("重新检测")) overlap.Refresh();
        var report = overlap.Last;
        if (report != null)
        {
            ToolboxHelp.SameLineIfFits(f * 9);
            ImGui.TextDisabled(overlap.Scanning ? "正在检测…" : $"更新于 {report.CheckedAt:HH:mm:ss}");
        }
        if (overlap.Busy) ImGui.TextColored(ToolboxUi.Accent, "正在核对原值、运行状态与保存结果…");
        else if (overlap.Message is { } message)
        {
            if (ImGui.SmallButton("关闭提示##overlap")) overlap.Dismiss();
            ToolboxHelp.SameLineIfFits(8 * f);
            ImGui.TextWrapped(message);
        }
        if (report == null)
        {
            ImGui.TextWrapped("正在读取已加载插件的开关。只检查已适配的项目，不会自动更改设置。");
            return true;
        }

        Span<int> counts = stackalloc int[5];
        counts.Clear();
        foreach (var item in report.Rows) counts[Bucket(item)]++;
        for (var i = 0; i < counts.Length; ++i)
        {
            if (i == 4 && counts[i] == 0 && overlapFilter != i) continue;
            var label = OverlapTabs[i] + " " + counts[i];
            if (i != 0) ToolboxHelp.SameLineIfFits(ImGui.CalcTextSize(label).X + 2 * ImGui.GetStyle().FramePadding.X);
            if (ToolboxUi.Tab(label, overlapFilter == i))
            {
                overlapFilter = i;
                resetOverlapScroll = true;
            }
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##featureSearch", "在此分类搜索功能或插件", ref overlapSearch, 80))
            resetOverlapScroll = true;

        ImGui.TextWrapped(overlapFilter switch
        {
            0 => "两边都已开启，不代表执行了两次。关闭只改按钮标明的一项。",
            1 => "仅在特定职业、地图或操作中重叠。关闭会影响该功能的其他场景。",
            2 => "这些插件各有分工，建议保留。加载状态不能证明每项联动都在运行。",
            3 => "按原插件、版本和配置逐项恢复，其他设置不变。",
            _ => "已保存的开关均为开启，当前无法核实运行状态。请打开对应插件检查。",
        });
        if (report.Unreadable.Length != 0)
            ImGui.TextWrapped("部分开关或记录未能读取，已跳过未确认的项目。请核对 " + string.Join("、", report.Unreadable));
        var reason = overlap.Busy ? "正在处理" : CenterBlock();
        if (reason != null && !overlap.Busy && overlapFilter is not (2 or 4)) ImGui.TextWrapped(reason);
        var draw = ImGui.BeginChild("##overlapList", new Vector2(0, Math.Max(f * 9, ImGui.GetContentRegionAvail().Y)), false);
        try
        {
            if (!draw) return true;
            if (resetOverlapScroll) { ImGui.SetScrollY(0); resetOverlapScroll = false; }
            var term = overlapSearch.Trim();
            var found = false;
            foreach (var item in report.Rows)
            {
                if (Bucket(item) != overlapFilter) continue;
                var rule = item.Rule;
                bool Match(string value) => value.Contains(term, StringComparison.OrdinalIgnoreCase);
                if (term.Length != 0 && !(Match(rule.Title) || Match(rule.Target) || Match(rule.Keep) ||
                    Match(rule.Left) || Match(rule.Right) || Match(rule.Reason))) continue;
                found = true;
                ImGui.PushID(rule.Target);
                try { DrawOverlapItem(index, item, reason); }
                finally { ImGui.PopID(); }
            }
            if (!found) ImGui.TextDisabled(term.Length != 0 ? "没有匹配结果" : "此分类暂无项目");
        }
        finally { ImGui.EndChild(); }
        return true;
    }

    private static HelpTopic? LocalOption(string key) => key switch
    {
        "LocalToolkit.PveAutoAttack" => ToolboxHelp.PveAutoAttack,
        "LocalToolkit.AutoTankStanceOnDutyEntry" => ToolboxHelp.TankStance,
        "LocalToolkit.AutoSprint" => ToolboxHelp.Sprint,
        "LocalToolkit.AutoBestGearset" => MaintenanceHelpTopics.BestGearset,
        "LocalToolkit.PreventIdleLogout" => MaintenanceHelpTopics.Idle,
        "LocalToolkit.SkipStartupScreens" => MaintenanceHelpTopics.Session,
        "LocalToolkit.SkipExitCountdown" => MaintenanceHelpTopics.ExitCountdown,
        "LocalToolkit.AutoStoreGlamourOutfits" => MaintenanceHelpTopics.Dresser,
        "LocalToolkit.AutoStoreCabinetItems" => MaintenanceHelpTopics.Cabinet,
        "LocalToolkit.AllianceHealing" => ToolboxHelp.AllianceHealing,
        "Navex.ShowWaypoints" or "Navex.EnableDTR" => ToolboxHelp.Navigation,
        _ => null,
    };

    private void DrawOverlapItem(PluginCenterIndex index, OverlapMonitor.Finding item, string? reason)
    {
        var rule = item.Rule;
        var restoring = item.Backup != null;
        var linked = rule.Kind == OverlapKind.Linked;
        var owner = OverlapRule.Owner(rule.Target);
        var name = owner == "LocalToolkit" ? "AG" : rule.Left;
        var title = restoring ? $"{rule.Title}   ·   {rule.Left}" : $"{rule.Title}   ·   {rule.Left} / {rule.Right}";
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, ToolboxUi.Accent);
        try { ImGui.TextWrapped(title); }
        finally { ImGui.PopStyleColor(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(rule.Target + "\n" + rule.Keep);
        if (item.Backup is { } backup)
        {
            var state = !item.Verified ? "未核实" : item.Current == true ? "已开启" : "已关闭";
            ImGui.TextWrapped($"{backup.SavedUtc.ToLocalTime():MM-dd HH:mm}   原值为开启，当前{state}。");
            if (!item.CanChange)
                ImGui.TextWrapped("请核对原插件的加载状态、版本、配置档和当前开关。恢复记录会保留。");
        }
        else
        {
            if (!item.Verified)
                ImGui.TextWrapped("配置有交集，运行状态待核实。请检查当前角色使用的开关。");
            else ImGui.TextWrapped((linked ? "" : "建议保留 " + rule.Right + "。") + rule.Reason);
            if (item.Suspended) ImGui.TextWrapped("当前未满足 QST 16 的运行条件，需原版 BossMod 和 MTR，且 BMR 停用。");
        }
        if ((LocalOption(rule.Target) ?? LocalOption(rule.Keep)) is { } topic && ImGui.SmallButton("查看机灵设置"))
        {
            GoToTopic(topic);
            return;
        }
        if (!linked)
        {
            var caption = restoring ? item.Current == true ? "核实并移除记录" : "恢复 " + name : "关闭 " + name + " 此项";
            if (item.CanChange)
            {
                ImGui.BeginDisabled(reason != null);
                try
                {
                    if (ImGui.Button(caption) && reason == null) overlap!.Request(item);
                }
                finally { ImGui.EndDisabled(); }
                ToolboxHelp.SameLineIfFits(Em * 7);
            }
            else if (!restoring && !item.Suspended)
            {
                ImGui.TextDisabled("仅供核对");
                ToolboxHelp.SameLineIfFits(Em * 7);
            }
            if (owner != "LocalToolkit" && index.Local.FirstOrDefault(r => r.Id == owner)?.Plugin is
                    { IsLoaded: true, HasConfigUi: true } plugin && ImGui.SmallButton(rule.Left + " 设置"))
                QueueLaunch(plugin, true);
        }
        ImGui.Separator();
    }
}
