using FFXIVClientStructs.FFXIV.Client.Game;

namespace LocalToolkit;

internal sealed unsafe partial class DailyTiming
{
    // Capture *before* UseActionLocation consumes Dualcast/Swiftcast. A sheet
    // fallback cannot tell an instant proc from a hard cast, so don't use it
    // to infer a missing cast. Never touch the state of the other plugin.
    internal static (int Client, int Native) SampleCast(uint id)
    {
        if (id is 0 or >= 1_000_000 || ActionManager.MemberFunctionPointers.GetAdjustedCastTime == null)
            return (-1, -1);
        var client = ActionManager.GetAdjustedCastTime(ActionType.Action, id, true);
        var owner = Volatile.Read(ref active);
        if (owner?.enabled != true) return (client, client);
        try
        {
            if (owner.binding?.CastHook is { } hook)
                return (client, hook.Original(ActionType.Action, id, true, null));
        }
        catch (Exception e) { owner.Report(e); }
        return (client, -1);
    }
}
