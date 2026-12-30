using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Core;

namespace CadMcp.Host;

internal sealed class Recipes(string root)
{
    private sealed record Recipe(JsonNode Plan, JsonObject Defaults);
    private static string Key(string name)
    {
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,64}\z"))
            throw new CadFault("INVALID_RECIPE_NAME", "Use 1..64 ASCII letters, digits, underscores or hyphens");
        return "plan-" + name.ToLowerInvariant() + ".json";
    }

    private static JsonNode Parse(string json)
    {
        if (json.Length > 65536) throw new CadFault("PLAN_TOO_LARGE", "Maximum 65536 characters");
        return JsonNode.Parse(json) ?? throw new CadFault("INVALID_RECIPE", "Expected JSON");
    }

    private static JsonObject Parameters(string json) => Parse(json) as JsonObject
        ?? throw new CadFault("INVALID_PARAMETERS", "Expected a JSON object");

    private static object Expand(Recipe recipe, JsonObject overrides)
    {
        if (recipe.Plan is not JsonArray || recipe.Defaults is null)
            throw new CadFault("INVALID_RECIPE", "Invalid recipe data");
        var used = new HashSet<string>();
        JsonNode? Visit(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj.TryGetPropertyValue("$param", out var param))
                {
                    if (obj.Count != 1 || param is not JsonValue v || !v.TryGetValue<string>(out var key)
                        || !recipe.Defaults.TryGetPropertyValue(key, out var fallback))
                        throw new CadFault("INVALID_PARAMETER", "Each $param needs a named default");
                    used.Add(key);
                    return (overrides.TryGetPropertyValue(key, out var value) ? value : fallback)?.DeepClone();
                }
                var result = new JsonObject();
                foreach (var field in obj) result.Add(field.Key, Visit(field.Value));
                return result;
            }
            return node is JsonArray array ? new JsonArray(array.Select(Visit).ToArray()) : node?.DeepClone();
        }
        string operations = Visit(recipe.Plan)!.ToJsonString();
        if (recipe.Defaults.Concat(overrides).Any(pair => !used.Contains(pair.Key)))
            throw new CadFault("UNKNOWN_PARAMETER", "Unused or unknown parameter");
        var plan = EditPlan.Parse(operations);
        if (plan.Any(op => EditPlan.IsNonAtomic(op.Text("op")!)))
            throw new CadFault("PREVIEW_REQUIRED", "Recipes support only previewable operations");
        return new { operations_json = operations, parameters = used.Order().ToArray(), count = plan.Length,
            executed = false, next = "Review handles and units, run cad_edit_preview, then cad_edit with the same plan and preview_hash." };
    }

    public object Save(string name, string plan, string defaults)
    {
        string path = Path.Combine(root, Key(name));
        var recipe = new Recipe(Parse(plan), Parameters(defaults));
        var preview = Expand(recipe, new());
        Directory.CreateDirectory(root);
        string temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(recipe));
            File.Move(temp, path);
        }
        catch (IOException) when (File.Exists(path)) { throw new CadFault("RECIPE_EXISTS", "Choose a new recipe name"); }
        finally { File.Delete(temp); }
        return new { name, saved = true, preview };
    }

    public string Version(string name)
    {
        var path=Path.Combine(root,Key(name));
        return File.Exists(path) && new FileInfo(path).Length<=1024*1024 ? Portable.Hash(File.ReadAllBytes(path)) : "";
    }

    public object Read(string? name, string parameters)
    {
        if (name is null)
        {
            var names = Directory.Exists(root) ? Directory.EnumerateFiles(root, "plan-*.json")
                .Select(f => Path.GetFileNameWithoutExtension(f)[5..]).Order().Take(501).ToArray() : [];
            return new { names = names.Take(500).ToArray(), truncated = names.Length > 500 };
        }
        var file = new FileInfo(Path.Combine(root, Key(name)));
        if (!file.Exists) throw new CadFault("RECIPE_NOT_FOUND", name);
        if (file.Length > 1024 * 1024) throw new CadFault("INVALID_RECIPE", "Recipe too large");
        var recipe = JsonSerializer.Deserialize<Recipe>(File.ReadAllBytes(file.FullName))
            ?? throw new CadFault("INVALID_RECIPE", name);
        return Expand(recipe, Parameters(parameters));
    }
}
