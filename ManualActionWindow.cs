namespace LocalToolkit;

internal enum VisitInputSource { Manual, NativeSpell, BmrSpell }

internal readonly record struct VisitInputStamp(long Inputs, long Overrides)
{
    // BMR may see Teleport before the native hook, or both hooks can see it.
    // Preserve every unrelated press even when it arrives in that same frame.
    internal VisitInputStamp Next(uint action, VisitInputSource source)
    {
        var candidate = action == 5 && source is VisitInputSource.NativeSpell or VisitInputSource.BmrSpell;
        return new(Inputs + 1, Overrides + (candidate ? 0 : 1));
    }

    internal bool Interrupts(VisitInputStamp earlier, bool ownedRoute, string? stage) =>
        Overrides != earlier.Overrides || Inputs != earlier.Inputs && (!ownedRoute || stage != "Teleporting");
}

// This is an input grace period, never a second action queue. Only extend it for a
// native state observed after a player input. A new button always wins immediately.
internal sealed class ManualActionWindow
{
    private long until, checkUntil;
    private bool following;
    private readonly (uint Action, ulong Target, long Until)[] failures = new (uint, ulong, long)[8];
    private int cursor;

    internal void Press(long now, int hold)
    {
        until = now + Math.Clamp(hold, 250, 1500);
        checkUntil = now + 30000;
        following = true;
    }

    internal bool Held(long now) => now < until;
    internal bool Tracking(long now) => following && now < checkUntil;

    internal void Update(long now, bool queued, bool aiming, bool casting, bool manualQueue)
    {
        if (!Tracking(now)) return;
        if (queued || aiming || casting || manualQueue)
            until = Math.Max(until, now + 120);
        else if (now >= until) following = false;
    }

    internal void Denied(long now, uint action, ulong target)
    {
        if (action == 0 || !Explicit(target)) return;
        failures[cursor++ & 7] = (action, target, now + 450);
    }

    internal void StateDenied(long now, uint action, ulong target)
    {
        if (action != 0) failures[cursor++ & 7] = (action, target, now + 180);
    }

    internal bool Waiting(long now, uint action, ulong target)
    {
        foreach (var entry in failures)
            if (now < entry.Until && entry.Action == action && entry.Target == target) return true;
        return false;
    }

    internal static bool Explicit(ulong target) => target is not (0 or 0xE0000000 or ulong.MaxValue);

    internal void Reset()
    {
        following = false;
        until = checkUntil = cursor = 0;
        Array.Clear(failures);
    }
}
