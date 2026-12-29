using System.Numerics;
using System.Reflection;
using LocalToolkit;
using static LocalToolkit.NavigationEngine;
using static LocalToolkit.NavigationMode;
using static LocalToolkit.NavigationState;

internal static class NavigationPolicyTests
{
    internal static void Run(Assembly toolkit, Action<bool, string> check)
    {
        NavigationStatus idle = new(Idle, CanRoute: true), readOnly = new(Idle), query = new(Calculating, CanRoute: true);
        NavigationStatus mine = new(Moving, CanRoute: true, Own: true), legacy = new(Moving, CanRoute: true);
        var all = new NavigationSnapshot(idle, idle, readOnly);
        check(all.Select(PreferRealm) == Vnav && all.Select(RealmOnly) == Realm &&
              all.Select(VnavOnly) == Vnav, "preferred and explicit providers");
        check(!all.CanSubmit(Navex) && !all.CanSubmit(None), "observation cannot command movement");
        var ready = all with { Navex = idle };
        check(ready.Select(PreferRealm) == Navex && ready.CanSubmit(Navex) &&
            ready.Select(PreferRealm, true, false) == Vnav && ready.Select(PreferRealm, true, true) == Realm,
            "Navex then vnavmesh then MappingTheRealm");
        check((ready with { Navex = query }).CanContinue(Navex, true, false) &&
            (ready with { Navex = mine }).CanContinue(Navex, false, true) &&
            !(ready with { Navex = mine }).CanContinue(Navex, false, false), "Navex ownership required");
        check((ready with { Vnav = query }).Select(PreferRealm, true, true) == None &&
            !(ready with { Vnav = query, Navex = mine }).CanContinue(Navex, false, true),
            "fallback must not bypass another query");
        check(default(NavigationSnapshot).Select(PreferRealm) == None, "missing engines");
        foreach (var unavailable in new[] { new NavigationStatus(NavigationState.Missing), new(Loading), readOnly })
        {
            var fallback = all with { Realm = unavailable };
            check(fallback.Select(PreferRealm) == Vnav && fallback.Select(RealmOnly) == None,
                "only before dispatch when ground routing unavailable");
            check(!fallback.CanContinue(Realm, true, false) && !fallback.CanSubmit(Realm),
                "never move on a stale query");
            check((all with { Vnav = unavailable }).Select(VnavOnly) == None, "vnav-only stays pinned");
        }
        foreach (var reserved in new[] { mine, query, new NavigationStatus(Moving), new(Paused), new(Unknown) })
        {
            foreach (var occupied in new[] { all with { Realm = reserved }, all with { Vnav = reserved }, all with { Navex = reserved } })
            {
                check(occupied.Yield && !occupied.CanSubmit(Realm) && !occupied.CanSubmit(Vnav) &&
                    occupied.Select(PreferRealm) == None && occupied.Select(RealmOnly) == None &&
                    occupied.Select(VnavOnly) == None, "foreign activity blocks every mode");
            }
            check(!(all with { Realm = mine, Navex = reserved }).CanContinue(Realm, false, true) &&
                  !(all with { Realm = mine, Vnav = reserved }).CanContinue(Realm, false, true) &&
                  !(all with { Realm = reserved, Vnav = legacy }).CanContinue(Vnav, false, true),
                  "external takeover during movement");
        }
        check((all with { Realm = query }).CanContinue(Realm, true, false) &&
            !(all with { Realm = query }).CanSubmit(Realm), "own pending query may finish but cannot start moving yet");
        check((all with { Realm = mine }).CanContinue(Realm, false, true) &&
            !(all with { Realm = mine }).CanContinue(Realm, false, false) &&
            !(all with { Realm = mine }).CanContinue(Realm, true, false), "MTR route distinguishes own task from takeover");
        check((all with { Vnav = legacy }).CanContinue(Vnav, false, true) &&
            !(all with { Vnav = legacy }).CanContinue(Vnav, false, false), "vnav plan identity required");
        check(!all.Active && !all.Yield && (all with { Navex = query }).Active &&
            !(all with { Realm = new(Loading) }).Active, "mesh builds alone never exempt sheathed pause");
        var type = toolkit.GetType("LocalToolkit.CombatApproach", true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var bound = type.GetMethod("BoundRoute", flags)!
            .CreateDelegate<Func<Vector3, IReadOnlyList<Vector3>, List<Vector3>>>();
        var sight = type.GetMethod("ConfirmsSightBlock", flags, [typeof(uint), typeof(bool)])!
            .CreateDelegate<Func<uint, bool, bool>>();
        var points = bound(Vector3.Zero, [new(6, 0, 0), new(6, 0, 12)]);
        check(points.Count == 2 && points[1] == new Vector3(6, 0, 4), "bound walked distance, not displacement");
        check(bound(Vector3.Zero, [new(float.NaN, 0, 0)]).Count == 0 &&
              bound(Vector3.Zero, [new(1, 2, 0)]).Count == 0 && bound(Vector3.Zero, [new(0.5f, 0, 0)]).Count == 0,
              "unsafe or negligible advances ignored");
        check(sight(562, false) && !sight(566, false) && sight(566, true) && !sight(0, true), "no range-only pursuit");
        var config = toolkit.GetType("LocalToolkit.Configuration", true)!;
        var created = Activator.CreateInstance(config)!;
        var field = config.GetProperty("ApproachNavigationMode")!;
        check((int)field.GetValue(created)! == 0 && !(bool)config.GetProperty("ApproachBlockedTarget")!.GetValue(created)!,
            "migration does not enable approach");
        field.SetValue(created, 2);
        check((int)field.GetValue(created)! == 2, "explicit legacy selection");
        field.SetValue(created, int.MaxValue);
        check((int)field.GetValue(created)! == 0, "invalid mode normalized");
    }
}
