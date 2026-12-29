using Lumina.Excel.Sheets;

namespace LocalToolkit;

internal readonly record struct VisitWorld(uint Id, string Name);

internal static class WorldVisitCatalog
{
    // The CN sheet marks even live worlds as non-public. The old, same-name
    // rows have an empty DC. Confirm availability again in WorldTravelSelect.
    internal static VisitWorld[] Build(IEnumerable<World> sheet) =>
        sheet.Where(w => w.RowId is >= 1000 and <= ushort.MaxValue && w.DataCenter.RowId != 0 &&
                w.DataCenter.ValueNullable?.Region.RowId == 5)
            .Select(w => new VisitWorld(w.RowId, w.Name.ToString().Trim()))
            .Where(w => w.Name.Length > 0 && w.Name.All(c => c is >= '\u3400' and <= '\u9fff'))
            .GroupBy(w => w.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.First()).OrderBy(w => w.Name, Comparer<string>.Create(PinyinOrder.Compare)).ToArray();

    internal static VisitWorld Resolve(IEnumerable<VisitWorld> worlds, string input, uint home)
    {
        var query = input.Trim();
        if (query.Length == 0) return default;
        var isHome = query.Equals("home", StringComparison.OrdinalIgnoreCase) || query == "回原服";
        uint id = isHome ? home : uint.TryParse(query, out var n) ? n : 0;
        if (isHome && home == 0) return default;
        VisitWorld found = default;
        foreach (var w in worlds)
        {
            if (id == 0 ? query != w.Name : w.Id != id) continue;
            if (found.Id != 0) return default;
            found = w;
        }
        return found;
    }

    internal static (uint Id, uint Territory) Hub(uint preferred, uint here) =>
        (preferred is 8 or 2 or 9 ? preferred : here switch { 132 => 2u, 130 => 9u, _ => 8u }) switch
        {
            2 => (2, 132), 9 => (9, 130), _ => (8, 129),
        };

    internal static string Command(uint id) => $"/agworld {id}";
}
