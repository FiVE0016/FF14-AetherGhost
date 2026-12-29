using Lumina.Excel.Sheets;

namespace LocalToolkit;

internal readonly record struct InnRoom(uint Id, uint City, uint Crystal, string Name, string Town)
{
    internal bool Nearby(uint area) => area == City || (City, area) is (129, 128) or (130, 131) or (132, 133);
    internal string Label => $"{Town} · {Name}";
}

internal static class TravelCatalog
{
    // A city has several districts and some innkeepers have several
    // story-dependent actors. Target the actual room via its zero-gil Warp.
    private static uint MainCrystal(uint room) => room switch
    {
        177 => 8, 178 => 9, 179 => 2, 429 => 70, 629 => 111, 843 => 133, 990 => 182, 1205 => 216,
        _ => 0,
    };

    internal static InnRoom[] Rooms(IEnumerable<Warp> warps, IEnumerable<Aetheryte> crystals)
    {
        var cities = crystals.Where(c => c.IsAetheryte && !c.Invisible && c.Territory.RowId > 0)
            .ToDictionary(c => c.RowId);
        var rooms = new List<InnRoom>();
        foreach (var warp in warps)
        {
            var id = warp.TerritoryType.RowId;
            var crystal = MainCrystal(id);
            if (crystal == 0 || !cities.TryGetValue(crystal, out var city) ||
                warp.WarpCondition.ValueNullable is not { Gil: 0 } || warp.PopRange.RowId == 0 ||
                warp.TerritoryType.ValueNullable is not { } territory || territory.TerritoryIntendedUse.RowId != 2 ||
                territory.ContentFinderCondition.RowId != 0 || territory.IsPvpZone) continue;
            var name = territory.PlaceName.ValueNullable?.Name.ToString();
            var town = city.PlaceName.ValueNullable?.Name.ToString();
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(town))
                rooms.Add(new(id, city.Territory.RowId, crystal, name, town));
        }
        return rooms.DistinctBy(r => r.Id).OrderBy(r => r.Id).ToArray();
    }

    internal static InnRoom Choose(InnRoom[] rooms, uint preferred, uint area, IReadOnlyDictionary<uint, uint> costs)
    {
        if (preferred != 0) return rooms.FirstOrDefault(r => r.Id == preferred);
        var nearby = rooms.FirstOrDefault(r => r.Id == area || r.Nearby(area));
        if (nearby.Id != 0) return nearby;
        return rooms.Where(r => costs.ContainsKey(r.Crystal)).OrderBy(r => costs[r.Crystal]).ThenBy(r => r.Id).FirstOrDefault();
    }

    internal static bool Matches(uint id, string name, string zone, string query) =>
        query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        zone.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        id.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal);

    internal static uint Exact(IEnumerable<(uint Id, string Name)> rows, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var matches = rows.Where(r => r.Id != 0 && (r.Name.Equals(value, StringComparison.OrdinalIgnoreCase) ||
            r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == value)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : 0;
    }

    internal static bool Arrived(uint start, uint goal, uint current, bool transition) =>
        goal != 0 && current == goal && (start != goal || transition);
}
