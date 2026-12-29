using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace LocalToolkit.MovementCast;

internal sealed unsafe class CastCoordinator : IDisposable
{
    private const string Command = "/castcoord";
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly ICondition condition;
    private readonly IObjectTable objects;
    private readonly ICommandManager commands;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly Func<bool> enabled, evadeEnabled;
    private readonly CastEscape escape;
    internal string EvadeStatus => escape.Status;
    private readonly Action<bool> setEnabled;
    private readonly BossMovement boss;
    private readonly ManualTargetGuard targetGuard;
    private readonly ManualActionPriority? manual;
    private readonly CliffGuardModule? cliffGuard;
    private readonly CastWindow window = new();
    private readonly RetryGuard retries = new();
    private bool sampling;
    internal long LastInput { get; private set; }
    private readonly Hook<ActionManager.Delegates.UseAction> use;
    private readonly Hook<ActionManager.Delegates.UseActionLocation> location;
    private uint territory;
    private ulong playerId;
    private int blocked;
    private string last = "无";
    private long nextLog, nextError;

    internal CastCoordinator(IDalamudPluginInterface pi, IGameInteropProvider interop, IFramework framework,
        IClientState client, ICondition condition, IObjectTable objects, ICommandManager commands,
        IChatGui chat, IPluginLog log, ITargetManager targets, IDataManager data,
        Func<bool> enabled, Func<bool> evadeEnabled, Action<bool> setEnabled, CliffGuardModule? cliffGuard = null,
        PartySupport? partySupport = null, DutyCountdownMonitor? countdown = null, ManualActionPriority? manual = null)
    {
        this.framework = framework;
        this.client = client;
        this.condition = condition;
        this.objects = objects;
        this.commands = commands;
        this.chat = chat;
        this.log = log;
        this.enabled = enabled;
        this.evadeEnabled = evadeEnabled;
        escape = new(data, log);
        this.setEnabled = setEnabled;
        this.cliffGuard = cliffGuard;
        this.manual = manual;
        boss = new(pi);
        targetGuard = new(pi, client, framework, targets, objects, data, log, partySupport, countdown);
        use = interop.HookFromAddress<ActionManager.Delegates.UseAction>(
            ActionManager.Addresses.UseAction.Value, UseAction);
        var ownsCommand = false;
        try
        {
            location = interop.HookFromAddress<ActionManager.Delegates.UseActionLocation>(
                ActionManager.Addresses.UseActionLocation.Value, UseAtLocation);
            try
            {
                if (!commands.AddHandler(Command, new CommandInfo(OnCommand) { HelpMessage = "查看移动与咏唱协调状态。on/off 保存启停。" }))
                    throw new InvalidOperationException("无法注册 " + Command);
                ownsCommand = true;
                try
                {
                    use.Enable();
                    location.Enable();
                    targetGuard.Start();
                    framework.Update += Update;
                }
                catch { targetGuard.Dispose(); throw; }
            }
            catch { location.Dispose(); throw; }
        }
        catch
        {
            try { use.Dispose(); }
            finally { if (ownsCommand) commands.RemoveHandler(Command); }
            throw;
        }
    }

    internal string Status => $"自动读条保护已开启。移动信息：{boss.ProviderName ?? "等待战斗"}。已推迟 {blocked} 次请求。";

    internal bool ShouldDelayBossAction(uint actionId) =>
        ShouldBlock(ActionManager.Instance(), ActionType.Action, actionId, false, "BossMod");

    private void Update(IFramework _)
    {
        try
        {
            var p = objects.LocalPlayer;
            var coordinate = enabled();
            var evade = evadeEnabled();
            if (!(coordinate || evade) || !client.IsLoggedIn || p == null || p.IsDead || client.IsPvP ||
                !condition[ConditionFlag.InCombat] || condition[ConditionFlag.BetweenAreas] ||
                condition[ConditionFlag.BetweenAreas51])
            {
                Reset();
                return;
            }
            if (territory != client.TerritoryType || playerId != p.GameObjectId)
            {
                Reset();
                territory = client.TerritoryType;
                playerId = p.GameObjectId;
            }
            sampling = true;
            var manager = ActionManager.Instance();
            var now = Environment.TickCount64;
            var finite = boss.TryGetCastWindow(out var seconds, out var reborn);
            var pos = p.Position;
            if (coordinate)
            {
                ObserveCast(manager, now);
                window.Update(now, new Vector2(pos.X, pos.Z), boss.ProviderName != null,
                    finite ? seconds : float.PositiveInfinity);
            }
            else
            {
                window.Clear();
                retries.Clear();
            }
            if (!evade || condition[ConditionFlag.Mounted] || condition[ConditionFlag.OccupiedInCutSceneEvent] ||
                condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78])
                escape.Reset();
            else if (escape.Update(manager, reborn, playerId, pos, now))
                retries.ForgetCurrentCast();
        }
        catch (Exception ex) { Reset(); ReportError(ex); }
    }

    private void Reset()
    {
        sampling = false;
        escape.Reset();
        window.Clear();
        retries.Clear();
    }

    private void ObserveCast(ActionManager* manager, long now)
    {
        if (manager != null)
            retries.Observe(manager->CastActionId, manager->LastUsedActionSequence,
                manager->CastTimeTotal > manager->CastTimeElapsed && manager->CastActionId != 0, now);
    }

    private bool ShouldBlock(ActionManager* manager, ActionType type, uint id, bool adjust, string? confirmedSource = null)
    {
        try
        {
            var now = Environment.TickCount64;
            if (!sampling || type != ActionType.Action || !framework.IsInFrameworkUpdateThread) return false;
            var coordinate = enabled();
            var risk = evadeEnabled() && escape.HasDanger(now);
            if (coordinate) ObserveCast(manager, now);
            if (!risk && (!coordinate || !window.HasRestriction(now) && now >= retries.LatestHoldUntil)) return false;
            var source = confirmedSource ?? targetGuard.IdentifySource();
            if (source == null) return false;
            int ms = CastTiming.GetMilliseconds(manager, type, id, adjust);
            if (ms <= 0) return false;
            var reason = risk && escape.Blocks(now, ms, id) ? "机制避险，暂缓重新吟唱" :
                coordinate ? window.BlockReason(now, ms) ?? (retries.Blocks(source, now) ? "自动读条连续提前结束" : null) : null;
            if (reason == null) return false;
            blocked++;
            last = $"{source} · 技能 {id} · {ms} ms · {reason}";
            if (now >= nextLog)
            {
                nextLog = now + 3000;
                log.Information($"已推迟 {last}（累计 {blocked} 次请求）");
            }
            return true;
        }
        catch (Exception ex) { ReportError(ex); return false; }
    }

    private bool UseAction(ActionManager* self, ActionType type, uint id, ulong target, uint extra,
        ActionManager.UseActionMode mode, uint combo, bool* area)
    {
        if (framework.IsInFrameworkUpdateThread && client.IsPvP)
            return use.Original(self, type, id, target, extra, mode, combo, area);
        if (type == ActionType.Action && mode == ActionManager.UseActionMode.None &&
            manual != null && manual.CheckDailyStance(self, id) is { } allow)
        {
            if (!allow)
            {
                if (area != null) *area = false;
                return false;
            }
            var submitted = use.Original(self, type, id, target, extra, mode, combo, area);
            manual.StanceReceipt(id, submitted);
            return submitted;
        }
        // Yield to recent button and macro requests without touching their queue.
        if (!RaiseWrath.InRotation && mode is ActionManager.UseActionMode.None or ActionManager.UseActionMode.Macro)
            LastInput = Environment.TickCount64;
        var opened = false;
        try
        {
            if (manual?.ShouldSkipInput(type, id, target, mode, out opened) == true ||
                targetGuard.ShouldPauseAutomaticAction(type, id) || !targetGuard.TryRoute(self, type, id, ref target) ||
                cliffGuard?.BlockDash(self, type, id, target, null, executing: false) == true ||
                (mode == ActionManager.UseActionMode.None && ShouldBlock(self, type, id, true)))
            {
                if (area != null) *area = false;
                return false;
            }
            return use.Original(self, type, id, target, extra, mode, combo, area);
        }
        finally { if (opened) manual!.EndInput(); }
    }

    private bool UseAtLocation(ActionManager* self, ActionType type, uint id, ulong target,
        Vector3* pos, uint extra, byte flags)
    {
        if (framework.IsInFrameworkUpdateThread && client.IsPvP)
            return location.Original(self, type, id, target, pos, extra, flags);
        if (type == ActionType.Action && framework.IsInFrameworkUpdateThread && manual != null)
        {
            var fixedRaise = RaiseExecution.FixedTarget(id, target);
            var knownAuto = RaiseWrath.InRotation && !fixedRaise && !manual.InsideSlot;
            manual.Record(fixedRaise ? "复活协调" : manual.InsideSlot ? "输入候选" : knownAuto ? "Wrath" : "未分类",
                id, target, "最终施放入口");
            if (!fixedRaise && !manual.InsideSlot && manual.Holding &&
                (knownAuto || targetGuard.IdentifySource() != null)) return false;
        }
        if (targetGuard.ShouldPauseAutomaticAction(type, id) || !targetGuard.TryRoute(self, type, id, ref target, pos) ||
            cliffGuard?.BlockDash(self, type, id, target, pos, executing: true) == true ||
            ShouldBlock(self, type, id, false)) return false;
        var watch = enabled() && sampling && type == ActionType.Action && framework.IsInFrameworkUpdateThread && self != null;
        var sequence = watch ? self->LastUsedActionSequence : (ushort)0;
        var result = location.Original(self, type, id, target, pos, extra, flags);
        try
        {
            if (watch && result && self->LastUsedActionSequence != sequence && self->CastActionId == id &&
                self->CastTimeTotal - self->CastTimeElapsed >= 0.8f && targetGuard.IdentifySource() is { } source)
                retries.Start(source, id, self->LastUsedActionSequence, Environment.TickCount64, (int)(self->CastTimeTotal * 1000));
        }
        catch (Exception ex) { ReportError(ex); }
        return result;
    }

    private void ReportError(Exception ex)
    {
        long now = Environment.TickCount64;
        if (now < nextError) return;
        nextError = now + 10000;
        log.Warning(ex, "当前请求已放行，协调状态读取失败。");
    }

    private void OnCommand(string _, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "off": setEnabled(false); Reset(); break;
            case "on": setEnabled(true); break;
            case "": case "status": break;
            default: chat.Print("用法：/castcoord [status|on|off]"); return;
        }
        var provider = boss.ProviderName ?? "暂无";
        chat.Print($"移动与咏唱协调 {(enabled() ? "开启" : "暂停")}。最近战斗的移动信息来源：{provider}。已识别自动长读条 {retries.ConfirmedStarts} 次，提前结束 {retries.EarlyEnds} 次。已推迟 {blocked} 次请求。最近一次：{last}");
        chat.Print($"手动目标优先已转向 {targetGuard.Redirected} 次自动技能，拦下 {targetGuard.Blocked} 次不适用的自动技能。");
    }

    public void Dispose()
    {
        framework.Update -= Update;
        try { targetGuard.Dispose(); }
        finally
        {
            try { location.Dispose(); }
            finally
            {
                try { use.Dispose(); }
                finally { commands.RemoveHandler(Command); }
            }
        }
    }
}
