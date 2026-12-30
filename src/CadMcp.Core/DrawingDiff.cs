using System.Text.Json;

namespace CadMcp.Core;

/// <summary>Saved model-space observations. Shape is an ordered vector in drawing units.</summary>
public sealed record DrawingItem(string Handle, string Type, string Layer, double[] Shape, string? Text = null);
public sealed record DrawingSample(int Units, DrawingItem[] Entities, Dictionary<string, int> Unsupported);

public static class DrawingDiff
{
    public const int MaximumEntities = 20000;
    public const int MaximumValues = 500000;

    public static string[] Selection(string? handle, string? handlesJson)
    {
        if ((handle is null) == (handlesJson is null))
            throw new CadFault("INVALID_HANDLE", "Use either handle or handles_json");
        string[] handles;
        try { handles = handle is not null ? [handle] : JsonSerializer.Deserialize<string[]>(handlesJson!) ?? []; }
        catch (JsonException) { throw new CadFault("INVALID_HANDLE", "Expected JSON array of hexadecimal handles"); }
        if (handles.Length is < 1 or > 500 || handles.Any(h => string.IsNullOrEmpty(h) || h.Length > 16 || !h.All(Portable.AsciiHexDigit)
            || !long.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var n) || n <= 0))
            throw new CadFault("INVALID_HANDLE", "Expected 1..500 positive hexadecimal handles");
        return handles.Select(h => h.TrimStart('0').ToUpperInvariant()).Distinct().ToArray();
    }

    private sealed record Change(string Kind, string? BeforeHandle, string? AfterHandle, string Type, string? BeforeLayer, string? AfterLayer);

    public static object Compare(DrawingSample before, DrawingSample after, double grid, int offset, int limit)
    {
        if (before.Units != after.Units)
            throw new CadFault("UNITS_MISMATCH", "Convert both drawings to the same INSUNITS before comparison");
        if (!double.IsFinite(grid) || grid <= 0)
            throw new CadFault("INVALID_GRID", "grid must be positive in drawing units");
        if (offset < 0 || limit is < 1 or > 500)
            throw new CadFault("INVALID_PAGE", "offset >= 0, limit 1..500");

        string Signature(DrawingItem item)
        {
            double[] shape = item.Shape.Select(x => Math.Round(x / grid)).ToArray();
            if (shape.Any(x => !double.IsFinite(x))) throw new CadFault("INVALID_GRID", "Non-finite geometry or grid too small");
            for (int i = 0; i < shape.Length; i++) if (shape[i] == 0) shape[i] = 0; // normalize negative zero
            if (item.Type == "LINE" && shape.AsSpan(0, 3).SequenceCompareTo(shape.AsSpan(3)) > 0)
                shape = [.. shape[3..], .. shape[..3]];
            return JsonSerializer.Serialize(new { item.Type, item.Layer, item.Text, shape });
        }

        // Match identical handles first within each signature, then consume equal
        // geometry one-to-one. Duplicate copies must retain their multiplicity.
        var old = before.Entities.ToDictionary(e => e.Handle);
        var current = after.Entities.ToDictionary(e => e.Handle);
        var keys = after.Entities.ToDictionary(e => e.Handle, Signature);
        var oldKeys = before.Entities.ToDictionary(e => e.Handle, Signature);
        int stable = 0;
        foreach (var item in before.Entities)
            if (keys.TryGetValue(item.Handle, out var key) && oldKeys[item.Handle] == key)
            {
                old.Remove(item.Handle);
                current.Remove(item.Handle);
                stable++;
            }
        var groups = current.Values.GroupBy(e => keys[e.Handle]).ToDictionary(g => g.Key, g => new Queue<DrawingItem>(g));
        var ambiguous = new HashSet<string>();
        foreach (var group in old.Values.ToArray().GroupBy(e => oldKeys[e.Handle]))
        {
            if (!groups.TryGetValue(group.Key, out var pool)) continue;
            if (pool.Count != group.Count())
            {
                foreach (var e in pool) ambiguous.Add(e.Handle);
                foreach (var e in group) ambiguous.Add(e.Handle);
            }
            foreach (var item in group)
            {
                if (!pool.TryDequeue(out var match)) break;
                old.Remove(item.Handle);
                current.Remove(match.Handle);
            }
        }
        int unchanged = before.Entities.Length - old.Count;
        bool reliable = stable > 0 && stable * 2 >= unchanged;
        bool complete = before.Unsupported.Count == 0 && after.Unsupported.Count == 0;
        var changes = new List<Change>();
        var counts = new Dictionary<string, int>();
        void Add(string kind, DrawingItem? a, DrawingItem? b)
        {
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            changes.Add(new(kind, a?.Handle, b?.Handle, (a ?? b)!.Type, a?.Layer, b?.Layer));
        }
        foreach (var item in old.Values)
        {
            if (current.TryGetValue(item.Handle, out var same) && item.Type == same.Type)
            {
                Add(reliable && !ambiguous.Contains(item.Handle) ? "modified" : "ambiguous", item, same);
                current.Remove(item.Handle);
            }
            else Add(!complete ? "unmatched_before" : ambiguous.Contains(item.Handle) ? "ambiguous" : "removed", item, null);
        }
        foreach (var item in current.Values)
            Add(!complete ? "unmatched_after" : ambiguous.Contains(item.Handle) ? "ambiguous" : "added", null, item);
        if (offset > changes.Count) throw new CadFault("INVALID_PAGE", "offset exceeds change count");
        var page = changes.Skip(offset).Take(limit).ToArray();
        return new { scope = "saved_model_space", insunits = before.Units, grid, complete, unchanged, stable_handles = stable,
            handle_matching = reliable, unsupported_before = before.Unsupported, unsupported_after = after.Unsupported,
            counts, total_changes = changes.Count, offset, next_offset = changes.Count - offset > limit ? offset + limit : (int?)null,
            changes = page,
            before_handles_json = JsonSerializer.Serialize(page.Where(c => c.Kind is "modified" or "removed").Select(c => c.BeforeHandle)),
            after_handles_json = JsonSerializer.Serialize(page.Where(c => c.Kind is "modified" or "added").Select(c => c.AfterHandle)),
            limitations = "Geometry, text and layer only. Coordinates rounded to grid. No styles, paper space or nested geometry. Unmatched shapes do not prove deletion of an object." };
    }
}
