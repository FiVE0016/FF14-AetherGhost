using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LocalToolkit.WinMan;

internal sealed class OverlapMonitor : IDisposable
{
    internal sealed record Finding(OverlapRule Rule, FeatureBackup? Backup, bool? Current, bool CanChange,
        bool Suspended, bool Verified, string? Profile);
    internal sealed record Report(Finding[] Rows, Dictionary<string, OverlapAccess.Provider> Providers,
        string[] Unreadable, DateTime CheckedAt, bool IncompatibleQuest);
    private sealed record Disk(Dictionary<string, OverlapAccess.Provider> Providers, Dictionary<string, bool> Flags,
        Dictionary<string, FeatureBackup> Recovery, HashSet<string> Damaged);

    private readonly OverlapAccess access;
    private readonly OverlapLedger ledger;
    private readonly string configDirectory;
    private readonly IPluginLog log;
    private Task<Disk>? scan;
    private Task<bool?>? verify;
    private Finding? requested;
    private FeatureBackup? checking;
    private bool restoring, locked;
    private long nextScan, nextPoll, timeout;
    internal Report? Last { get; private set; }
    internal string? Message { get; private set; }
    internal bool Scanning => scan != null;
    internal bool Busy => requested != null || locked;

    internal OverlapMonitor(IDalamudPluginInterface pi, ToolboxPreferences preferences, IPluginLog log, string directory)
    {
        this.log = log;
        access = new(pi, preferences);
        configDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))!;
        ledger = new(Path.Combine(directory, "feature-backups"));
    }

    internal void Refresh() => nextScan = 0;
    internal void Dismiss() => Message = null;

    internal void Request(Finding item)
    {
        if (Busy || !item.CanChange || Last == null || !Last.Rows.Contains(item) ||
            item.Rule.Kind == OverlapKind.Linked) return;
        requested = item;
        Message = null;
    }

    private Disk ReadDisk(Dictionary<string, OverlapAccess.Provider> providers)
    {
        var versions = providers.ToDictionary(pair => pair.Key, pair => pair.Value.Version);
        var flags = OverlapSnapshot.Read(configDirectory, versions);
        var recovery = new Dictionary<string, FeatureBackup>();
        var damaged = new HashSet<string>();
        foreach (var key in OverlapLedger.Keys)
        {
            try { if (ledger.Read(key) is { } entry) recovery[key] = entry; }
            catch (Exception) { damaged.Add(key); }
        }
        foreach (var name in providers.Keys) flags[name] = true;
        return new(providers, flags, recovery, damaged);
    }

    internal static bool SameProviders(Dictionary<string, OverlapAccess.Provider> first,
        Dictionary<string, OverlapAccess.Provider> second) =>
        first.Count == second.Count && first.All(p => second.GetValueOrDefault(p.Key) == p.Value);

    private Report Evaluate(Disk data)
    {
        var states = data.Flags;
        access.AddPreferences(states);
        var live = new Dictionary<string, bool?>();
        bool? Read(string key)
        {
            if (!live.TryGetValue(key, out var value)) live[key] = value = access.Read(key);
            return value;
        }
        var unreadable = new HashSet<string>();
        var questBlocked = states.ContainsKey("BossModReborn") || !states.ContainsKey("BossMod") ||
            !states.ContainsKey("MappingTheRealm");
        var rows = new List<Finding>();
        foreach (var rule in OverlapRules.All)
        {
            var key = rule.Target;
            var owner = OverlapRule.Owner(key);
            var other = OverlapRule.Owner(rule.Keep);
            var backup = data.Recovery.GetValueOrDefault(key);
            if (backup == null && (!states.ContainsKey(owner) || !states.ContainsKey(other) ||
                rule.Requires != null && !states.ContainsKey(rule.Requires))) continue;
            if (data.Damaged.Contains(key)) unreadable.Add("恢复记录 · " + rule.Title);
            if (!states.ContainsKey(key)) unreadable.Add(rule.Left);
            if (backup == null && !states.ContainsKey(rule.Keep)) unreadable.Add(rule.Right);
            if (backup == null && !rule.Applies(states)) continue;
            if (rule.Kind == OverlapKind.Linked)
            {
                rows.Add(new(rule, null, null, false, false, true, null));
                continue;
            }

            var current = states.ContainsKey(owner) ? Read(key) : null;
            var profile = states.ContainsKey(owner) ? access.Profile(key) : null;
            var matches = current.HasValue && states.TryGetValue(key, out var saved) && current == saved;
            // For navigation the character's runtime choice can override the global default.
            if (backup == null && other is "MappingTheRealm" or "vnavmesh" or "DailyRoutines")
            {
                var keep = Read(rule.Keep);
                if (keep == false) continue;
                if (!keep.HasValue) matches = false;
            }
            var suspended = (owner == "Questionable" || other == "Questionable") && questBlocked;
            var same = data.Providers.TryGetValue(owner, out var provider) &&
                (provider.Id != Guid.Empty || owner == "LocalToolkit") &&
                (backup == null || backup.Installation == provider.Id && backup.Version == provider.Version &&
                    backup.Profile == profile);
            var writable = matches && same && !data.Damaged.Contains(key) &&
                (backup != null || !suspended) && (backup != null && current == true || access.CanChange(key));
            rows.Add(new(rule, backup, current, writable, suspended, matches, profile));
        }
        return new(rows.ToArray(), data.Providers, unreadable.Order().ToArray(), DateTime.Now, questBlocked);
    }

    internal void Tick(bool visible, bool loggingOut, Func<string?> block)
    {
        var now = Environment.TickCount64;
        if (checking == null && requested == null && !visible && scan == null) return;
        try
        {
            if (checking != null) { Verify(now); return; }
            if (requested != null && (!visible || loggingOut)) { Finish("已取消尚未执行的操作。"); return; }
            if (requested != null && !locked)
            {
                if (block() is { } why) { Finish(why); return; }
                if (!PluginCatalog.TryEnter()) { Finish("插件中心正在处理其他操作。"); return; }
                locked = true;
                // Start a fresh read after the click, not a scan already in flight.
                scan = null;
                nextScan = 0;
            }
            if (scan == null)
            {
                if (!visible || now < nextScan || (!locked && PluginCatalog.Busy)) return;
                var providers = access.Providers();
                scan = Task.Run(() => ReadDisk(providers));
                nextScan = now + 10000;
                return;
            }
            if (!scan.IsCompleted) return;
            var completed = scan;
            scan = null;
            var data = completed.GetAwaiter().GetResult();
            if (!SameProviders(data.Providers, access.Providers()))
            {
                Last = null;
                Finish("插件加载状态有变，请重新核对。");
                return;
            }
            var snapshot = Evaluate(data);
            if (requested is { } action)
            {
                if (block() is { } why) { Finish(why); return; }
                var fresh = snapshot.Rows.FirstOrDefault(f => f.Rule == action.Rule);
                if (Last == null || !SameProviders(Last.Providers, data.Providers) || fresh != action || !action.CanChange)
                {
                    Last = snapshot;
                    Finish("开关、版本或配置发生变化，已取消操作。");
                    return;
                }
                Change(action, data, now);
            }
            else Last = snapshot;
        }
        catch (Exception ex)
        {
            var change = Busy;
            log.Warning("[重复检测] {Error}", DiagnosticPrivacy.Error(ex.GetBaseException()));
            Finish(change ? "未能确认操作结果，请核对原插件及恢复记录。" : "部分设置暂时无法读取，请稍后刷新。");
            if (!change) { Last = null; nextScan = now + 10000; }
        }
    }

    private void Change(Finding item, Disk data, long now)
    {
        var key = item.Rule.Target;
        var owner = data.Providers[OverlapRule.Owner(key)];
        var backup = item.Backup ?? new FeatureBackup(key, owner.Id, owner.Version, true, DateTime.UtcNow, item.Profile);
        restoring = item.Backup != null;
        if (restoring)
        {
            if (ledger.Read(key) != backup) throw new InvalidOperationException();
        }
        else ledger.Save(backup);
        // A manually restored setting only needs verification, never a second toggle.
        if (!restoring || item.Current != backup.Original) access.Apply(backup, restoring);
        checking = backup;
        nextPoll = now + 300;
        timeout = now + 8000;
    }

    private void Verify(long now)
    {
        var item = checking!;
        if (now < nextPoll) return;
        var provider = access.Providers().GetValueOrDefault(OverlapRule.Owner(item.Key));
        if (provider?.Version != item.Version || provider.Id != item.Installation || access.Profile(item.Key) != item.Profile)
        {
            Finish("插件或配置已切换，保留恢复记录。");
            return;
        }
        if (now > timeout)
        {
            Finish("未能同时确认运行状态和已保存值，已保留恢复记录。请刷新核对。");
            return;
        }
        if (verify is { IsCompleted: false }) return;
        var live = access.Read(item.Key);
        if (verify != null)
        {
            var persisted = verify.GetAwaiter().GetResult();
            verify = null;
            if (live == restoring && persisted == restoring)
            {
                if (restoring) ledger.Complete(item, live.Value, persisted.Value);
                var rule = requested!.Rule;
                Finish($"{rule.Left} · {rule.Title} 已" + (restoring ? "恢复原值。" : "关闭，可在「可恢复」中还原。"));
                return;
            }
        }
        nextPoll = now + 350;
        if (live == restoring) verify = Task.Run(() => OverlapAccess.ReadSaved(configDirectory, item));
    }

    private void Finish(string? message)
    {
        if (locked) PluginCatalog.Exit();
        locked = false;
        requested = null;
        checking = null;
        verify = null;
        scan = null;
        Message = message;
        nextScan = 0;
    }

    public void Dispose() => Finish(null);
}
