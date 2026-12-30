namespace LocalToolkit.WinMan;

internal enum OverlapKind { Both, Conditional, Linked }

// Direction expresses a recommendation, never ownership of the switch.
// A bare ID denotes the whole plugin. Qualified keys denote individual options.
internal sealed record OverlapRule(OverlapKind Kind, string Title, string Target, string Keep,
    string Reason, string? Requires = null)
{
    internal static string Owner(string key) => key.Split('.', 2)[0];
    internal static string Label(string id) => id switch
    {
        "LocalToolkit" => "AETHER GHOST", "Dredgen" => "DREDGEN", "Wayfinder" => "WAYFINDER", "BossModReborn" => "BMR",
        "DailyRoutines" => "Daily", "MappingTheRealm" => "MTR", "Questionable" => "QST",
        _ => id,
    };
    internal string LeftId => Owner(Target);
    internal string RightId => Owner(Keep);
    internal string Left => Label(LeftId);
    internal string Right => Label(Owner(Keep));
    internal bool Applies(IReadOnlyDictionary<string, bool> states) =>
        states.GetValueOrDefault(Target) && states.GetValueOrDefault(Keep) &&
        (Requires == null || states.GetValueOrDefault(Requires));
}

internal static class OverlapRules
{
    internal static readonly OverlapRule[] All =
    [
        new(OverlapKind.Both, "PvE 自动普攻", "DailyRoutines.AutoEnableAttack", "BossModReborn.AutoAutos",
            "BMR 会根据倒计时、友方目标等条件决定是否开始普攻。"),
        new(OverlapKind.Both, "PvE 自动普攻", "LocalToolkit.PveAutoAttack", "BossModReborn.AutoAutos",
            "BMR 已管理普攻。需要 AETHER GHOST 的目标保护时也可以改关 BMR 的普攻。"),
        new(OverlapKind.Both, "读条时限制移动", "DailyRoutines.AutoCastMovementLock", "BossModReborn.PreventMovingWhileCasting",
            "BMR 可结合走位处理读条，避免两套限制同时阻止起步。"),
        new(OverlapKind.Both, "目标死亡停读", "DailyRoutines.AutoCancelCast", "BossModReborn.CancelCastOnDeadTarget",
            "交给正在协调战斗移动的 BMR 处理，减少重复取消。"),
        new(OverlapKind.Both, "远敏团速", "DailyRoutines.AutoPeloton", "BossModReborn.AutoPeloton",
            "BMR 的非战斗团速已开启。收刀暂停影响团速时可恢复 Daily。"),
        new(OverlapKind.Both, "位移朝向镜头", "DailyRoutines.AutoActionAlignCamera", "BossModReborn.AlignDashToCamera",
            "统一由一处处理位移方向，注意两者适用技能可能不同。"),
        new(OverlapKind.Both, "跳过开屏", "DailyRoutines.SkipLogo", "LocalToolkit.SkipStartupScreens",
            "工具箱已负责开屏和标题页。更改从下次启动生效，不影响欢迎页。"),
        new(OverlapKind.Both, "寻路状态栏", "Navex.EnableDTR", "vnavmesh.EnableDTR",
            "保留跑本使用的 vnavmesh 状态栏。只隐藏 Navex 的状态，不停用引擎。"),
        new(OverlapKind.Both, "寻路路径点", "Navex.ShowWaypoints", "vnavmesh.ShowWaypoints",
            "两套显示均开。保留跑本路线，若要观察 Navex 自己的路径请保留两项。"),
        new(OverlapKind.Both, "进本自动盾姿", "LocalToolkit.AutoTankStanceOnDutyEntry", "DailyRoutines.AutoTankStance",
            "Daily 已负责盾姿，避免两处同时请求切换。"),
        new(OverlapKind.Both, "防挂机", "LocalToolkit.PreventIdleLogout", "DailyRoutines.PreventAFK",
            "Daily 已开启全局防挂机，工具箱无需另行处理。"),
        new(OverlapKind.Both, "退出读秒", "LocalToolkit.SkipExitCountdown", "DailyRoutines.InstantLogout",
            "两项都处理退出过程，保留一项便于排查退出问题。"),
        new(OverlapKind.Conditional, "前线地图点位", "DailyRoutines.m_90eee9a4", "Dredgen.Radar",
            "DREDGEN 保留射程、描边和提示音。关闭 Daily 会停用整个点位模块，可能同时失去倒计时等附加显示。"),
        new(OverlapKind.Conditional, "前线人物显示", "DailyRoutines.m_c3e0d37c", "Dredgen.Radar",
            "只在前线有显示交集。关闭 Daily 人物显示不影响 DREDGEN 雷达。"),
        new(OverlapKind.Conditional, "醒梦", "DailyRoutines.AutoLucidDreaming", "WrathCombo.Lucid",
            "已启用包含醒梦的职业预设。Wrath 可配合循环安排插入时机，其他职业或不用连击时未必覆盖。"),
        new(OverlapKind.Conditional, "打断与眩晕", "DailyRoutines.AutoManageInterruptAction", "WrathCombo.Interrupt",
            "Wrath 的部分职业预设已含打断或眩晕。仅在使用对应预设时重叠。"),
        new(OverlapKind.Conditional, "下踢与插言", "DailyRoutines.AutoReplaceLowBlowWithInterject", "WrathCombo.TankInterrupt",
            "坦克连击已配置打断。关闭 Daily 后，手动下踢不再由该模块替换为插言。"),
        new(OverlapKind.Conditional, "自动冲刺", "LocalToolkit.AutoSprint", "MappingTheRealm.UseSprint",
            "MTR 只在路线需要时冲刺。若只想寻路时冲刺可关闭工具箱，日常跑图仍要自动冲刺则保留两项。"),
        new(OverlapKind.Conditional, "最强装备", "LocalToolkit.AutoBestGearset", "AutoDuty.AutoEquip",
            "AutoDuty 在跑本流程中换装，工具箱在切换套装后处理。仅在不需要日常换装时关闭工具箱。"),
        new(OverlapKind.Conditional, "批量整理投影柜", "DailyRoutines.AutoGlamourDresser", "LocalToolkit.AutoStoreGlamourOutfits",
            "工具箱打开柜子后自动整理。需要手动批量操作时可保留 Daily，避免同时操作。"),
        new(OverlapKind.Conditional, "批量整理收藏柜", "DailyRoutines.AutoStoreToCabinet", "LocalToolkit.AutoStoreCabinetItems",
            "工具箱可按已保存的收纳条件处理。Daily 的批量入口只在操作相同物品时重合。"),
        new(OverlapKind.Conditional, "副本开宝箱", "DailyRoutines.AutoOpenTreasures", "AutoDuty.LootTreasure",
            "跑本时可交给 AutoDuty，关闭 Daily 会影响其他副本中的自动开箱。"),
        new(OverlapKind.Conditional, "自动修理", "AutoDuty.Repair", "DailyRoutines.AutoRepair",
            "Daily 可日常修理，AutoDuty 按轮次及耐久阈值触发。保留跑本兜底也可以。"),
        new(OverlapKind.Conditional, "钓鱼防挂机", "AutoHook.ResetAfkTimer", "DailyRoutines.PreventAFK",
            "Daily 提供全局防挂机。AutoHook 只在钓鱼流程中重置计时。"),
        new(OverlapKind.Conditional, "任务 QTE", "DailyRoutines.AutoQTE", "Questionable.ClearTimeManeuvers",
            "QST 仅负责任务流程，其他副本如需 QTE 辅助请保留 Daily。"),
        new(OverlapKind.Conditional, "任务狙击", "DailyRoutines.AutoSnipeQuest", "Questionable.SkipSniping",
            "QST 执行对应任务时已有处理。日常手动任务仍可能需要 Daily。"),
        new(OverlapKind.Conditional, "任务自动修理", "Questionable.RepairGear", "DailyRoutines.AutoRepair",
            "Daily 负责日常修理，QST 只在任务流程中按阈值触发。"),
        new(OverlapKind.Conditional, "任务自动接受", "DailyRoutines.AutoQuestAccept", "Questionable.ConfigureTextAdvance",
            "QST 跑任务时会临时配置 TextAdvance。平时也要自动接任务可保留 Daily。", "TextAdvance"),
        new(OverlapKind.Conditional, "任务自动完成", "DailyRoutines.AutoQuestComplete", "Questionable.ConfigureTextAdvance",
            "QST 通过 TextAdvance 协调交任务，仅在自动任务运行时重叠。", "TextAdvance"),
        new(OverlapKind.Conditional, "任务物品提交", "DailyRoutines.AutoRequestItemSubmit", "Questionable.ConfigureTextAdvance",
            "QST 运行时配置 TextAdvance 提交物品，其他提交窗口不一定覆盖。", "TextAdvance"),
        new(OverlapKind.Conditional, "自动跳过对话", "DailyRoutines.AutoTalkSkip", "TextAdvance.TalkSkip",
            "按 TextAdvance 的对话规则处理，减少多个插件同时推进对话。"),
        new(OverlapKind.Conditional, "自动跳过过场", "DailyRoutines.AutoCutsceneSkip", "TextAdvance.CutsceneSkip",
            "TextAdvance 的跳过与确认均已开启，可统一由它处理。"),
        new(OverlapKind.Conditional, "自动接取任务", "DailyRoutines.AutoQuestAccept", "TextAdvance.QuestAccept",
            "TextAdvance 按配置接取任务，关闭一侧可减少两次确认。"),
        new(OverlapKind.Conditional, "自动完成任务", "DailyRoutines.AutoQuestComplete", "TextAdvance.QuestComplete",
            "两项都可能处理任务完成窗口。请保留符合自己奖励选择习惯的一侧。"),
        new(OverlapKind.Conditional, "任务物品提交", "DailyRoutines.AutoRequestItemSubmit", "TextAdvance.ItemSubmit",
            "两边都可能提交物品，关闭前请核对非任务窗口的处理需求。"),
        new(OverlapKind.Conditional, "任务对白翻页", "Wayfinder.Advance", "DailyRoutines.AutoTalkSkip",
            "WAYFINDER 只处理已核实的任务。自己控制节奏时还要核对快速跳过。"),
        new(OverlapKind.Conditional, "快速跳过任务对白", "Wayfinder.SkipDialogue", "DailyRoutines.AutoTalkSkip",
            "WAYFINDER 会先让 Daily 处理，关闭快速跳过仍可按正常节奏翻页。"),
        new(OverlapKind.Conditional, "任务过场跳过", "Wayfinder.SkipCutscenes", "DailyRoutines.AutoCutsceneSkip",
            "WAYFINDER 只跳过归属已核实的任务过场。Daily 还可能处理其他动画。"),
        new(OverlapKind.Conditional, "任务对白翻页", "Wayfinder.Advance", "TextAdvance.TalkSkip",
            "两侧都可能推进任务对白，快速跳过是单独的开关。"),
        new(OverlapKind.Conditional, "快速跳过任务对白", "Wayfinder.SkipDialogue", "TextAdvance.TalkSkip",
            "只关闭快速跳过时，正常节奏翻页仍由单独开关控制。"),
        new(OverlapKind.Conditional, "任务过场跳过", "Wayfinder.SkipCutscenes", "TextAdvance.CutsceneSkip",
            "两个插件都可能尝试跳过游戏允许跳过的剧情。"),
        new(OverlapKind.Linked, "接取后的剧情处理", "Wayfinder.SkipOnAccept", "DailyRoutines.AutoQuestAccept",
            "Daily 可负责接取，WAYFINDER 只在实际接到任务后处理剧情，不代为接取。"),
        new(OverlapKind.Conditional, "治疗目标重定向", "DailyRoutines.AutoRedirectActionTarget", "WrathCombo.RetargetHealingActionsToStack",
            "Wrath 使用治疗目标优先级。Daily 的重定向还可能影响其他技能，请先核对目标规则。"),
        new(OverlapKind.Linked, "选技与机制站位", "WrathCombo", "BossModReborn",
            "Wrath 提供连击，BMR 可负责机制和移动。仅凭同时加载无法判定两套循环都在出招。"),
        new(OverlapKind.Linked, "跨队治疗与复活", "LocalToolkit.AllianceHealing", "WrathCombo",
            "工具箱协调外队支援与本队优先级，Wrath 提供本队治疗和技能入口。"),
        new(OverlapKind.Linked, "统一寻路与回退", "MappingTheRealm", "vnavmesh",
            "工具箱自动寻路依次尝试 Navex、vnavmesh、MTR，同一时间只用一套引擎移动。"),
        new(OverlapKind.Linked, "跑本导航", "AutoDuty", "vnavmesh",
            "AutoDuty 使用 vnavmesh 路径接口。隐藏路线显示即可，不要为此停用引擎。"),
        new(OverlapKind.Linked, "任务对话控制", "Questionable.ConfigureTextAdvance", "TextAdvance",
            "QST 会按任务步骤配置 TextAdvance，后者提供对话和提交操作。"),
        new(OverlapKind.Linked, "战利品窗口与分配", "DailyRoutines.AutoOpenNeedGreed", "LazyLoot",
            "Daily 打开战利品窗口，LazyLoot 管理掷骰规则。"),
        new(OverlapKind.Linked, "画质与性能", "SodiumXIV", "LithiumXIV",
            "Sodium 侧重画面输出，Lithium 侧重主线程和渲染优化。"),
    ];
}
