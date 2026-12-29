using System.Numerics;
using System.Reflection;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameAction = Lumina.Excel.Sheets.Action;

namespace LocalToolkit.MovementCast;

internal sealed unsafe class CastEscape(IDataManager data, IPluginLog log)
{
    // Same tail allowance as Reborn's AIController. The movement lock is
    // checked separately because the server can confirm the cast even earlier.
    private const float SlideSeconds = .5f;
    private long sampled = -1;
    private float leeway;
    private uint cancelledId;
    private ushort cancelledSequence;
    private int count;
    private string state = "等待 PvE 战斗";
    internal string Status => $"{state}。本次加载已请求中断 {count} 次。";

    internal static bool NeedsCancel(float remaining, float seconds) =>
        float.IsFinite(remaining) && float.IsFinite(seconds) && seconds >= 0 &&
        remaining - SlideSeconds > seconds;

    internal void Reset()
    {
        state = "等待 PvE 战斗";
        sampled = -1;
        cancelledId = 0;
    }

    internal bool HasDanger(long now) => sampled >= 0 && now - sampled is >= 0 and <= 200;
    internal bool Blocks(long now, int ms, uint id) => HasDanger(now) && ms > 0 &&
        NeedsCancel(ms / 1000f, Math.Max(0, leeway - (now - sampled) / 1000f)) && OrdinaryCast(id);

    private bool OrdinaryCast(uint id) => id != 0 &&
        data.GetExcelSheet<GameAction>().GetRowOrDefault(id) is { } action && CombatAction(action);

    // Job replacements (Iaijutsu, Ruby Rite, successive paints) can have
    // IsPlayerAction=false. They still have a job category and a learned level.
    internal static bool CombatAction(GameAction action) =>
        !action.IsPvP && action.ActionCategory.RowId is 2 or 3 && action.Cast100ms > 0 &&
        (action.IsPlayerAction || action.ClassJobCategory.RowId > 1 && action.ClassJobLevel > 0);

    internal bool Update(ActionManager* manager, Assembly? reborn, ulong playerId, Vector3 position, long now)
    {
        sampled = -1;
        var casting = manager != null && manager->CastActionType == ActionType.Action &&
            manager->CastActionId != 0 && manager->CastTimeElapsed >= 0 && manager->CastTimeTotal > manager->CastTimeElapsed;
        if (!casting || manager->CastActionId != cancelledId || manager->LastUsedActionSequence != cancelledSequence)
            cancelledId = 0;
        if (reborn == null || !EvadeNavigation.TryCastDanger(reborn, playerId, position, out leeway))
        {
            state = reborn == null || !EvadeNavigation.Available(reborn)
                ? "等待 BossMod Reborn 完整自动移动并跟随自己" : "未发现需要避让的脚下机制";
            return false;
        }
        sampled = now;
        state = "正在避让脚下机制";
        if (!casting || cancelledId != 0) return false;
        var id = manager->CastActionId;
        var remaining = manager->CastTimeTotal - manager->CastTimeElapsed;
        if (!OrdinaryCast(id) || !EvadeNavigation.CastLocksMovement(reborn)) return false;
        if (!NeedsCancel(remaining, leeway))
        {
            state = remaining <= leeway ? "来得及读完，保留吟唱" : "可以滑步避让，保留吟唱";
            return false;
        }
        if (UIState.Addresses.Instance.Value == 0 || Hotbar.Addresses.CancelCast.Value == 0 || UIState.Instance() == null)
        {
            state = "当前版本的中断吟唱接口未就绪";
            return false;
        }

        // One native request per cast. Never edit movement, the target or either action queue.
        cancelledId = id;
        cancelledSequence = manager->LastUsedActionSequence;
        UIState.Instance()->Hotbar.CancelCast();
        count++;
        state = "已请求中断吟唱，优先避险";
        log.Information($"[机制避险优先于吟唱] 技能 {id} 剩余 {remaining:F2} 秒，最迟 {leeway:F2} 秒后起步，已请求中断。");
        return true;
    }
}
