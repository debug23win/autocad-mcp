using System.Text;
using CadMcp.Core;

namespace CadMcp.Host;

/// <summary>Serialize acceptance across stdio hosts. Never resume an interrupted file write.</summary>
internal sealed class LocalOperations(string root)
{
    private (string Folder, string Key) Location(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 96 || id.Any(c => !Portable.AsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new CadFault("INVALID_OPERATION_ID", "Use 1..96 ASCII letters, digits, hyphens or underscores");
        string key = Portable.Hash(Encoding.UTF8.GetBytes(id));
        return (Path.Combine(root, key[..2]), key);
    }

    public object Status(string id)
    {
        var (folder, key) = Location(id);
        var entry = new OperationJournal(folder).Find(key);
        if(entry?.Request is {} request)
            foreach(var pair in new[]{("CAD_MCP_SESSION_ID","session_id"),("CAD_MCP_DOCUMENT_ID","document_id")})
                if(Environment.GetEnvironmentVariable(pair.Item1) is {Length:>0} pin && request.Data.Text(pair.Item2) is {} target && pin!=target)
                    throw new CadFault("PROJECT_SCOPE_MISMATCH","Local receipt belongs to another project");
        return new { operation_id = id, state = entry?.State switch
        {
            null => "not_found", "running" or "queued" => "unknown", var state => state
        }, result = entry?.Result, historical = true };
    }

    public async Task<object> Write(string id, string tool, object arguments, Func<Task<object>> action)
    {
        if (CadAccess.ReadOnly) throw new CadFault("HELPER_READ_ONLY", "Review helpers cannot write local files");
        var (folder, key) = Location(id);
        Directory.CreateDirectory(folder);
        using var gate = Acquire(Path.Combine(folder, key + ".lock"));
        var journal = new OperationJournal(folder);
        var request = new Request(id, tool, "local", "local", Data: Wire.Element(arguments));
        if (journal.Begin(key, request) is { } prior)
        {
            if (prior.Result?.Error is { } error) throw new CadFault(error.Code, error.Message);
            if (prior.Result?.Data is { } data) return data;
            throw new CadFault("OPERATION_UNCERTAIN", "Local write interrupted. Inspect the destination before further changes.");
        }
        journal.Running(key);
        object result;
        try { result = await action(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string code = e switch
            {
                CadFault fault => fault.Code,
                OperationCanceledException => "CANCELLED",
                System.ComponentModel.Win32Exception => "DXF_BACKEND_MISSING",
                _ => "WORKFLOW_FAILED"
            };
            journal.Complete(key, Response.Fail(request, code, e.Message));
            throw new CadFault(code, e.Message);
        }
        return journal.Complete(key, new Response(id, "completed", result)).Data!;
    }

    private static FileStream Acquire(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException) { throw new CadFault("OPERATION_BUSY", "Cannot lock local receipt. Check status before retrying."); }
    }
}
