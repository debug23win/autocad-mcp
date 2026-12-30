using System.Reflection;
using CadMcp.Core;
using ModelContextProtocol.Server;

namespace CadMcp.Host;

internal static class ToolProfiles
{
    internal static string Current => Environment.GetEnvironmentVariable("CAD_MCP_PROFILE")?.Trim().ToLowerInvariant() ?? "all";

    internal static IEnumerable<McpServerTool> Create(string profile)
    {
        bool Include(string name) => profile switch
        {
            "all" => true,
            "offline" => name is "cad_find" or "cad_operation_status" or "cad_dxf_read" or "cad_dxf_write" or "cad_drawing_diff" or "cad_recipe"
                or "cad_recipe_save" or "cad_edit_help" or "cad_pdf_read" or "cad_steel_catalog",
            "read" => CadOperations.HelperAllowed.Contains(name) || CadOperations.HostTools.Contains(name) && name != "cad_web_download",
            "draft" => name.StartsWith("cad_db_", StringComparison.Ordinal) || name is "cad_find" or "cad_knowledge_save" or "cad_knowledge_search" or "cad_standard_check" or "cad_job" or "cad_pdf_review" or "cad_sessions" or "cad_documents" or "cad_context" or "cad_catalog" or "cad_outline"
                or "cad_search" or "cad_entity_get" or "cad_edit_help" or "cad_edit_preview" or "cad_edit" or "cad_recipe"
                or "cad_recipe_save" or "cad_operation_status" or "cad_operation_list" or "cad_verify" or "cad_render"
                or "cad_review" or "cad_result_get" or "cad_cancel" or "cad_runtime_status" or "cad_changes" or "cad_focus",
            "civil" => name.StartsWith("cad_db_", StringComparison.Ordinal) || name is "cad_find" or "cad_operation_status" or "cad_standard_check" || name.StartsWith("cad_vertical_", StringComparison.Ordinal) || name is "cad_sessions"
                or "cad_documents" or "cad_context" or "cad_catalog" or "cad_search" or "cad_entity_get" or "cad_result_get"
                or "cad_takeoff" or "cad_properties" or "cad_render" or "cad_outline" or "cad_changes" or "cad_runtime_status",
            _ => throw new ArgumentException("CAD_MCP_PROFILE must be all, read, draft, civil or offline")
        };
        foreach (var method in typeof(CadTools).GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (method.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } name } && Include(name))
                yield return McpServerTool.Create(method);
    }
}
