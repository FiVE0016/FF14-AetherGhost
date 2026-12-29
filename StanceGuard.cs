using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace LocalToolkit;

internal sealed unsafe partial class ManualActionPriority
{
    private readonly ICallGateSubscriber<string> travelState;
    private (uint Player, uint Territory, uint Action) lastStance;
    private long stanceUntil, stanceLogAt;
    private string? stanceReason;

    private static bool StanceSkill(uint spell) => spell is 28 or 48 or 3629 or 16142 or >= 32065 and <= 32068;

    private bool DailyStance(uint id) => StanceSkill(id) && !inSlot && !disposed &&
        prefs.Current.GuardAutomaticStance && Local && StanceSource.FromDaily(pi);

    // Only evaluate after positively identifying Daily's AutoTankStance.
    internal static string? StanceBlock(uint jobId, uint requested, uint adjusted, bool active, bool busy,
        long now, long until)
    {
        if (!TankActions.TryGetStance(jobId, out var action) || requested != action.ActionId)
            return "解除动作或职业不匹配";
        if (active || adjusted != action.ActionId) return "盾姿已生效或技能已变为解除";
        if (now < until) return "等待上次自动请求结果";
        return busy ? "手动操作、动作占用、转场或交互中" : null;
    }

    private bool Boarding()
    {
        try { return travelState.HasFunction && travelState.InvokeFunc() == "UseWarp"; }
        catch (Exception) { return false; }
    }

    internal bool? CheckDailyStance(ActionManager* manager, uint id)
    {
        if (!StanceSkill(id)) return null;
        try
        {
            if (!DailyStance(id))
            {
                if (Local && prefs.Current.GuardAutomaticStance && prefs.Current.ManualActionDiagnostics)
                    StanceNote(id, "未确认来自 Daily 自动盾姿，按原流程处理");
                return null;
            }
            if (manager == null || flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ||
                objects.LocalPlayer is not { IsDead: false, Address: not 0 } me ||
                !TankActions.TryGetStance(me.ClassJob.RowId, out var stance) ||
                ActionManager.MemberFunctionPointers.GetAdjustedActionId == null)
            {
                StanceNote(id, "Daily 暂缓，角色或动作状态未就绪");
                return false;
            }
            var key = (me.EntityId, client.TerritoryType, id);
            var now = Environment.TickCount64;
            var busy = Holding || manager->ActionQueued || manager->AnimationLock > 0 || me.IsCasting ||
                flags[ConditionFlag.Casting] || flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] ||
                flags[ConditionFlag.Mounted] || flags[ConditionFlag.InFlight] || flags[ConditionFlag.MountOrOrnamentTransition] ||
                flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
                flags[ConditionFlag.OccupiedInQuestEvent] || flags[ConditionFlag.OccupiedInCutSceneEvent] ||
                flags[ConditionFlag.WatchingCutscene] || flags[ConditionFlag.WatchingCutscene78] ||
                (!flags[ConditionFlag.InCombat] && Boarding());
            var reason = StanceBlock(me.ClassJob.RowId, id, manager->GetAdjustedActionId(stance.ActionId),
                TankActions.HasStance(me, stance), busy, now, lastStance == key ? stanceUntil : 0);
            if (reason != null)
            {
                StanceNote(id, "Daily 暂缓，" + reason);
                return false;
            }
            lastStance = key;
            stanceUntil = now + 4000;
            return true;
        }
        catch (Exception error) { Warn(error); return null; }
    }

    internal void StanceReceipt(uint id, bool result)
    {
        if (!result) stanceUntil = Environment.TickCount64 + 450;
        StanceNote(id, result ? "Daily 请求已提交，等待游戏确认" : "Daily 提交返回失败，短暂退避");
    }

    private void StanceNote(uint id, string reason)
    {
        var now = Environment.TickCount64;
        if (stanceReason == reason && now < stanceLogAt) return;
        stanceReason = reason;
        stanceLogAt = now + 2000;
        log.Information("[盾姿协调] 区域 {Zone}，技能 {Id}，{Reason}。", client.TerritoryType, id, reason);
    }
}
