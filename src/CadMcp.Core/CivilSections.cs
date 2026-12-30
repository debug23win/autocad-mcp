using System.Collections;

namespace CadMcp.Core;

/// <summary>Read existing Civil 3D observations without importing criteria or rebuilding a corridor.</summary>
public static class CivilSections
{
    private static object? Get(object source, string name) => VendorReflection.TryGet(source, name);
    private static object? Number(object? source, string name) =>
        source is null ? null : VendorReflection.Scalar(Get(source, name));

    // Some Civil releases expose only Count and an integer indexer.
    private static IEnumerable<object> Items(object? source)
    {
        if (source is IEnumerable sequence)
        {
            foreach (var value in sequence) if (value is not null) yield return value;
            yield break;
        }
        if (source is null || Get(source, "Count") is not int count ||
            source.GetType().GetProperty("Item", [typeof(int)]) is not { } index)
            throw new NotSupportedException("Collection unavailable in this Civil API");
        for (int i = 0; i < count; i++)
            if (index.GetValue(source, [i]) is { } value) yield return value;
    }

    public static object Baselines(object corridor)
    {
        try
        {
            var rows = Items(Get(corridor, "Baselines")).Take(201).Select(b =>
            {
                var regions = Items(Get(b, "BaselineRegions")).Take(201)
                    .Select(r => VendorReflection.Scalars(r, ["Name", "StartStation", "EndStation"])).ToArray();
                return new { properties = VendorReflection.Scalars(b, ["Name", "StartStation", "EndStation"]),
                    feature_line_based = b.GetType().GetMethod("IsFeatureLineBased", Type.EmptyTypes)?.Invoke(b, null) as bool?,
                    regions = regions.Take(200).ToArray(), truncated = regions.Length > 200 };
            }).ToArray();
            return new { available = true, items = rows.Take(200).ToArray(), truncated = rows.Length > 200 || rows.Any(r => r.truncated) };
        }
        catch (Exception e) { return new { available = false, reason = VendorReflection.Describe(e) }; }
    }

    public static object Earthwork(object group)
    {
        try
        {
            var lists = Get(group, "MaterialLists");
            var rows = new List<object>();
            int budget = 2000;
            bool truncated = false;
            foreach (var list in Items(lists))
            {
                if (rows.Count >= 50 || budget == 0) { truncated = true; break; }
                var name = Number(list, "Name");
                try
                {
                    var guid = Get(list, "Guid") ?? throw new NotSupportedException("Missing material list GUID");
                    var method = group.GetType().GetMethod("GetTotalVolumeResultDataForMaterialList", [guid.GetType()]);
                    var result = method?.Invoke(group, [guid]) ?? throw new NotSupportedException("Total volumes unavailable");
                    var samples = result.GetType().GetMethod("GetResultsAlongSampleLines", Type.EmptyTypes)?.Invoke(result, null);
                    var stations = new List<object>();
                    bool complete = true;
                    double? cut = null, fill = null, last = null;
                    foreach (var sample in Items(samples))
                    {
                        if (budget == 0) { complete = false; truncated = true; break; }
                        budget--;
                        var area = Get(sample, "AreaResult");
                        var volume = Get(sample, "VolumeResult");
                        double? station = Number(sample, "Station") as double?;
                        cut = Number(volume, "CumulativeCutVolume") as double?;
                        fill = Number(volume, "CumulativeFillVolume") as double?;
                        if (station is null || station < last || cut is null || fill is null) complete = false;
                        last = station;
                        stations.Add(new { station, cut_area = Number(area, "CutArea"), fill_area = Number(area, "FillArea"),
                            cumulative_cut = cut, cumulative_fill = fill });
                    }
                    complete &= stations.Count > 0;
                    rows.Add(new { name, guid, stations, complete,
                        totals = complete ? new { cut, fill } : null });
                }
                catch (Exception e) { rows.Add(new { name, complete = false, reason = VendorReflection.Describe(e) }); }
            }
            return new { available = true, method = Number(lists, "VolumeCalculationMethodType"), material_lists = rows,
                truncated, basis = "Existing Civil QTO results per material list. Check project units and update status in Civil 3D." };
        }
        catch (Exception e) { return new { available = false, reason = VendorReflection.Describe(e) }; }
    }
}
