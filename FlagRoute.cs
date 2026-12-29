using System.Numerics;
using System.Reflection;

namespace LocalToolkit;

internal static class FlagRoute
{
    internal const int Fastest = 0, Cheapest = 1, FreeOnly = 2;
    internal const int Inherit = 0, Roulette = -1;
    internal const float Radius = 4.75f; // Leave a margin inside the 5m arrival check.

    internal static string FareName(int fare) => fare switch
    {
        Fastest => "最短耗时",
        Cheapest => "最低费用",
        _ => "不许付款",
    };

    internal static int ResolveMount(int mount, bool unlocked) =>
        mount > 0 && !unlocked ? Roulette : mount;

    // PathToMapFlag cannot carry a policy. PathToArea with includeHeight=false
    // resolves the floor in the destination zone, but would silently pick ward 1.
    internal static bool NeedsWard(bool sameZone, uint intendedUse) => !sameZone && intendedUse == 13;
    internal static Vector3 Center(Vector2 target) => new(target.X, 100f, target.Y);

    internal static Dictionary<string, object> Options(int fare, int mount, bool sameZone)
    {
        if (fare is < Fastest or > FreeOnly) throw new ArgumentOutOfRangeException(nameof(fare));
        if (mount is < Roulette or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(mount));
        Dictionary<string, object> options = new(StringComparer.Ordinal)
        {
            ["QueueIfBusy"] = false,
            ["ReplaceOwnRoute"] = false,
            ["LandAndDismount"] = false,
            ["StayInZone"] = sameZone,
            ["PreferFastest"] = fare != Cheapest,
            ["PreferCheapest"] = fare == Cheapest,
        };
        // Unset keys inherit the user's transport, flight, reserve and mount preferences.
        if (mount != Inherit)
        {
            options["UseMount"] = true;
            options["UseMountRoulette"] = mount == Roulette;
            options["MountId"] = (uint)Math.Max(0, mount);
        }
        if (fare == FreeOnly)
        {
            // Even a same-zone route can spend gil. Do not trust quotes or tickets.
            options["UseAetherytes"] = false;
            options["UseWarps"] = false;
            options["UseChocoboPorter"] = false;
            options["MinimumGilReserve"] = 999_999_999;
        }
        return options;
    }

    // Dalamud converts the dictionary to the provider's record. Unknown keys
    // are silently dropped, so validate the full contract before any submission.
    internal static bool Compatible(Assembly provider, Type options)
    {
        if (options.Assembly != provider || options.FullName != "MappingTheRealm.Ipc.MovementOptions") return false;
        foreach (var (key, value) in Options(FreeOnly, 1, true))
        {
            var property = options.GetProperty(key);
            if (property?.SetMethod is not { IsPublic: true } ||
                Nullable.GetUnderlyingType(property.PropertyType) != value.GetType()) return false;
        }
        return true;
    }

    internal static bool Accepts(Assembly provider, MethodInfo method) =>
        method.Module.Assembly == provider && method.ReturnType == typeof(Task) &&
        method.GetParameters() is [var zone, var point, var radius, var height, var options] &&
        zone.ParameterType == typeof(uint) && point.ParameterType == typeof(Vector3) &&
        radius.ParameterType == typeof(float) && height.ParameterType == typeof(bool) &&
        Compatible(provider, options.ParameterType);
}
