using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MountRow = Lumina.Excel.Sheets.Mount;

namespace LocalToolkit;

internal sealed partial class FlagTravel
{
    private string filter = "";
    private string? saveIssue;
    private long refreshMounts;
    private ulong mountOwner;
    private (int Id, string Name)[] mounts = [];

    private static unsafe bool Unlocked(uint id)
    {
        if (id is 0 or > ushort.MaxValue || PlayerState.Addresses.Instance.Value == 0 ||
            PlayerState.MemberFunctionPointers.IsMountUnlocked == null) return false;
        var state = PlayerState.Instance();
        return state != null && state->IsMountUnlocked(id);
    }

    private string MountName(int id) => id switch
    {
        FlagRoute.Inherit => "跟随 MTR 设置",
        FlagRoute.Roulette => "随机坐骑",
        _ => data.GetExcelSheet<MountRow>().GetRowOrDefault((uint)id)?.Singular.ToString() ?? $"坐骑 #{id}",
    };

    private void Save(Action<Configuration> change)
    {
        try { prefs.Update(change); saveIssue = null; }
        catch (Exception ex)
        {
            saveIssue = "旗标设置保存失败，已保留原设置。请重新选择并保存后再出发。";
            log.Warning("[前往旗标] 保存失败。{Error}", DiagnosticPrivacy.Error(ex));
        }
    }

    private void MountPicker(int current)
    {
        if (!ImGui.BeginCombo("旗标坐骑", MountName(current), ImGuiComboFlags.HeightLarge)) return;
        try
        {
            var now = Environment.TickCount64;
            var owner = client.IsLoggedIn ? player.ContentId : 0;
            if (mountOwner != owner || now >= refreshMounts)
            {
                mounts = owner == 0 ? [] : data.GetExcelSheet<MountRow>()
                    .Where(m => Unlocked(m.RowId))
                    .Select(m => (Id: (int)m.RowId, Name: m.Singular.ToString()))
                    .Where(m => !string.IsNullOrWhiteSpace(m.Name))
                    .OrderBy(m => m.Name, StringComparer.CurrentCulture).ThenBy(m => m.Id).ToArray();
                mountOwner = owner;
                refreshMounts = now + 5000;
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##flagMountSearch", "搜索坐骑名称或编号", ref filter, 80);
            void Pick(int id, string name)
            {
                if (!ImGui.Selectable(name, id == current)) return;
                Save(c => c.FlagMount = id);
                filter = "";
            }
            Pick(FlagRoute.Inherit, MountName(FlagRoute.Inherit));
            Pick(FlagRoute.Roulette, MountName(FlagRoute.Roulette));
            ImGui.Separator();
            var found = false;
            foreach (var (id, name) in mounts)
            {
                if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase) && !id.ToString().Contains(filter)) continue;
                Pick(id, $"{name}    #{id}");
                found = true;
            }
            if (!found) ImGui.TextDisabled("没有匹配的已解锁坐骑。");
        }
        finally { ImGui.EndCombo(); }
    }

    private static void Hint(string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    internal void DrawSettings()
    {
        PluginNotice.Draw(pi, PluginNeed.Realm, "非直达跨区、自动骑乘或飞行前往旗标");
        var em = ImGui.GetFontSize();
        var width = Math.Clamp(ImGui.GetContentRegionAvail().X - 8 * em, 4 * em, 15 * em);
        ImGui.BeginDisabled(Busy);
        try
        {
            ImGui.SetNextItemWidth(width);
            MountPicker(prefs.Current.FlagMount);
            Hint("仅用于前往旗标。可搜索当前角色已解锁坐骑。\n已骑乘时沿用当前坐骑，下次召唤才使用所选坐骑。\n指定坐骑未解锁时本次随机，飞行和骑乘距离沿用 MTR 设置。");
            var selected = prefs.Current.FlagFare;
            ImGui.SetNextItemWidth(width);
            if (ImGui.BeginCombo("费用策略##flagFare", FlagRoute.FareName(selected)))
            {
                try
                {
                    for (var i = FlagRoute.Fastest; i <= FlagRoute.FreeOnly; ++i)
                    {
                        if (!ImGui.Selectable(FlagRoute.FareName(i), selected == i)) continue;
                        var choice = i;
                        Save(c => c.FlagFare = choice);
                    }
                }
                finally { ImGui.EndCombo(); }
            }
            Hint("最短耗时按时间选路。最低费用先找免费路线，必要时仍会花钱。\n不许付款禁用大水晶传送、渡船和驿站，保留步行、骑乘及可用的免费城内交通。");
        }
        finally { ImGui.EndDisabled(); }
        if (saveIssue != null) ImGui.TextWrapped(saveIssue);
        else ImGui.TextWrapped(prefs.Current.FlagFare switch
        {
            FlagRoute.FreeOnly => "仅走免费路线，找不到就停止。",
            FlagRoute.Cheapest => "优先免费，没有免费路线时可能自动消耗金币。",
            _ => "优先节省时间，可能自动消耗金币。",
        });
    }
}
