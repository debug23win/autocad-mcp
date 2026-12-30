using System.ComponentModel;
using System.Text.Json;
using CadMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CadMcp.Host;

public sealed partial class CadTools
{
    private static string Storage(string folder) =>
        Environment.GetEnvironmentVariable("CAD_MCP_WORKFLOW_DIR") is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            ? Path.Combine(path, folder) : Wire.DataDirectory(folder);
    private static readonly LocalOperations LocalJournal = new(Storage("local-operations"));
    private static readonly Recipes Library = new(Storage("recipes"));

    private static async Task<CallToolResult> LocalTool(Func<Task<object>> run)
    {
        try { return new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(await run(), Wire.Json) }] }; }
        catch (CadFault e) { return HostError(e.Code, e.Message); }
        catch (OperationCanceledException) { return HostError("CANCELLED", "Cancelled or timed out. Check the output before retrying."); }
        catch (Win32Exception e) { return HostError("DXF_BACKEND_MISSING", e.Message); }
        catch (Exception e) when (e is KeyNotFoundException or Microsoft.Data.Sqlite.SqliteException or OverflowException or IndexOutOfRangeException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or FormatException)
        { return HostError("WORKFLOW_FAILED", e.Message); }
    }

    [McpServerTool(Name = "cad_recipe_save", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Save a named, previewable cad_edit array locally without executing it. Use {\"$param\":\"key\"} for a whole JSON value and supply defaults_json object. Choose a new name. No overwrite.")]
    public static Task<CallToolResult> RecipeSave(string operation_id, string name, string operations_json, string defaults_json = "{}") =>
        LocalTool(() => LocalJournal.Write(operation_id, "cad_recipe_save", new { name, operations_json, defaults_json },
            () => Task.FromResult(Library.Save(name, operations_json, defaults_json))));

    [McpServerTool(Name = "cad_recipe", ReadOnly = true)]
    [Description("List saved plans or expand one by name with optional parameters_json overrides. Verify references and units, then use cad_edit_preview before cad_edit. No drawing changes.")]
    public static Task<CallToolResult> Recipe(string? name = null, string parameters_json = "{}") =>
        LocalTool(() => Task.FromResult(Library.Read(name, parameters_json)));

    [McpServerTool(Name = "cad_dxf_read", ReadOnly = true)]
    [Description("Offline ezdxf model-space read. Absolute local DXF, up to 32 MiB. Shape arrays use XYZ: LINE endpoints, CIRCLE center/radius/normal, ARC center/start/end/normal, TEXT/MTEXT insert/height/radians/normal, LWPOLYLINE closed/normal/XYZ+bulge per vertex. Follow next_offset. Unsupported types counted separately.")]
    public static Task<CallToolResult> DxfRead(string path, CancellationToken ct, int offset = 0, int limit = 100) =>
        LocalTool(async () =>
        {
            if (offset < 0 || limit is < 1 or > 500) throw new CadFault("INVALID_PAGE", "offset >= 0, limit 1..500");
            var model = await OfflineDxf.Run(path, ct);
            if (offset > model.Entities.Length) throw new CadFault("INVALID_PAGE", "Offset beyond supported entities");
            var page = new List<DrawingItem>();
            int bytes = 0;
            foreach (var item in model.Entities.Skip(offset).Take(limit))
            {
                int size = JsonSerializer.SerializeToUtf8Bytes(item, Wire.Json).Length;
                if (bytes + size > 1024 * 1024)
                {
                    if (page.Count == 0) throw new CadFault("ENTITY_TOO_LARGE", "Entity exceeds 1 MiB");
                    break;
                }
                bytes += size;
                page.Add(item);
            }
            int end = offset + page.Count;
            return new { backend = "ezdxf", insunits = model.Units, model.Unsupported, supported = model.Entities.Length,
                entities = page, offset, next_offset = end < model.Entities.Length ? end : (int?)null,
                complete = offset == 0 && end == model.Entities.Length && model.Unsupported.Count == 0 };
        });

    [McpServerTool(Name = "cad_dxf_write", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Offline ezdxf. Create a new absolute local DXF or edit a copy of source_path. No overwrites. INSUNITS for new files only (4 mm). operations_json array 1..100: line(start,end), circle(center,radius), polyline(points XY,closed?), text(position,text,height), optional layer on creation; move(handle,displacement), erase(handle). Verify with cad_dxf_read. No DWG or live edits.")]
    public static Task<CallToolResult> DxfWrite(string operation_id, string output_path, string operations_json, CancellationToken ct, string? source_path = null, int insunits = 4) =>
        LocalTool(() => LocalJournal.Write(operation_id, "cad_dxf_write", new { output_path, operations_json, source_path, insunits }, async () =>
        {
            var model = await OfflineDxf.Run(source_path, ct, output_path, operations_json, insunits);
            return new { backend = "ezdxf", output_path, insunits = model.Units, supported = model.Entities.Length,
                model.Unsupported, verification = "reopened_entity_count", bytes = new FileInfo(output_path).Length };
        }));

    [McpServerTool(Name = "cad_drawing_diff", ReadOnly = true)]
    [Description("Compare two saved model spaces, same INSUNITS. Two DXFs use ezdxf offline. DWG requires session_id and document_id for native reading. LINE/CIRCLE/ARC/TEXT/MTEXT/LWPOLYLINE geometry and layer, rounded to grid. Inspect complete, unsupported types and ambiguous pairs. Follow next_offset. Highlight by handles only after confirming file and revision.")]
    public static Task<CallToolResult> DrawingDiffTool(string before_path, string after_path, CancellationToken ct,
        string? session_id = null, string? document_id = null, double grid = 0.000001, int offset = 0, int limit = 100)
    {
        if (before_path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) && after_path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            return LocalTool(async () => DrawingDiff.Compare(await OfflineDxf.Run(before_path, ct),
                await OfflineDxf.Run(after_path, ct), grid, offset, limit));
        if (ToolProfiles.Current == "offline")
            return Task.FromResult(HostError("DXF_ONLY", "Offline comparison requires two DXF files"));
        return Call("cad_drawing_diff", session_id, document_id, new { before_path, after_path, grid, offset, limit }, null, ct);
    }
}
