using System.Numerics;
using LocalToolkit;
using static LocalToolkit.EvadePolicy;

internal static class EvadePolicyTests
{
    internal static void Run(Action<bool, string> check)
    {
        check(Decide(false, 1, 0, .8f, .01f) == Intent.Walk, "a zero leeway can still leave time");
        check(Decide(false, 1, 0, 1.2f, .01f) == Intent.Urgent, "cannot walk clear");
        check(Decide(false, 0, 0, 2, .01f) == Intent.Walk, "no reliable deadline");
        check(Decide(false, 1, .2f, 1.4f, .01f) == Intent.Walk, "defer to BMR slack");
        check(Decide(true, 2, .5f, 1, .02f) == Intent.Prefer, "prefer dash independent");
        check(Decide(true, 2, .5f, 1, .121f) == Intent.Walk &&
              Decide(true, float.NaN, 0, 1, 0) == Intent.Walk, "invalid or stale plan");
        check(Fresh(1000, 1120) && !Fresh(1000,1121) && !Fresh(0,20) && !Fresh(1121,1120), "source freshness");
        var party = new PartyAttackWindow();
        party.Set(8, 111, [3,4,5,6,7,8]);
        check(!party.Watching(8) && !party.Watching(10) && party.Watching(4), "own party only");
        party.Receive(10, 32, 111);
        party.Receive(8, 32, 112);
        check(party.Recent(8,111,120).Member == 0, "ignore other team and self");
        party.Receive(4, 32, 500);
        check(party.Recent(8,111,5500).Enemy == 32 && party.Recent(8,111,5501).Enemy == 0,
            "fresh party hit and expiry");
        check(party.Recent(8,112,501).Enemy == 0 && party.Recent(3,111,501).Enemy == 0, "zone and player");
        party.Set(8,111,[7,8]);
        check(party.Recent(8,111,502).Enemy == 0,"departed party member");
        party.Set(8,111,[4,8]);
        party.Receive(4,55,600);
        party.Set(0,0,[]);
        check(party.Recent(8,111,700).Enemy == 0 && !party.Watching(4), "pause clears pending hits");
        var goal = Vector2.UnitX * 8;
        check(Useful(default, goal, goal, 6, 1.4f, .8f), "ahead and useful");
        foreach (var point in new Vector2[] { default, -goal, new(0,9), new(float.NaN,1), new(29,0) })
            check(!Useful(default, point, goal, 6, 1.4f, .8f), "reject unreachable/wrong direction");
        check(!Useful(default, goal, goal, 6, .2f, 1) && !Useful(default, goal, goal, 6, 1, .22f),
            "skip too late or slower dash");
        for (int mask = 0; mask < 64; ++mask)
            check(MayAct((mask&1)!=0, (mask&2)!=0, (mask&4)!=0, (mask&8)!=0, (mask&16)!=0,
                (mask&32)!=0, 1234, 1234) == (mask == 0), "manual and busy gates " + mask);
        check(!MayAct(false,false,false,false,false,false,1233,1234), "backoff");
        check(Receipt(1,1,3,3,7,7) && !Receipt(1,2,3,3,7,7) && !Receipt(1,1,3,4,7,7) &&
            !Receipt(1,1,3,3,0,0) && !Receipt(1,1,3,3,7,8), "match only actual sequence from self");
        check(Sprint(Intent.Urgent,true,1,.72f) && !Sprint(Intent.Urgent,false,1,.72f) &&
            !Sprint(Intent.Prefer,true,1,.72f) && !Sprint(Intent.Urgent,true,1,.1f), "sprint fallback");
    }
}
