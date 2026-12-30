using System.Diagnostics;
using System.Text.Json;
using CadMcp.Core;

namespace CadMcp.Host;

internal static class OfflineDxf
{
    internal static string Local(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")
            || !path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new CadFault("INVALID_PATH", "Use an absolute local .dxf path");
        return Path.GetFullPath(path);
    }

    public static async Task<DrawingSample> Run(string? source, CancellationToken ct,
        string? output = null, string? operations = null, int units = 4)
    {
        if (source is not null)
        {
            source = Local(source);
            var input = new FileInfo(source);
            if (!input.Exists) throw new CadFault("FILE_NOT_FOUND", source);
            if (input.Length > 32 * 1024 * 1024) throw new CadFault("FILE_TOO_LARGE", "DXF input limit is 32 MiB");
        }
        JsonElement? plan = null;
        if (output is not null)
        {
            if (CadAccess.ReadOnly) throw new CadFault("HELPER_READ_ONLY", "Cannot write a DXF");
            output = Local(output);
            LocalWorkPolicy.RequireLocal(output);
            if (File.Exists(output)) throw new CadFault("OUTPUT_EXISTS", "Use a new output path");
            if (units is < 0 or > 24 || operations is null or { Length: > 65536 })
                throw new CadFault("INVALID_PLAN", "Use INSUNITS 0..24 and at most 65536 characters");
            using var json = JsonDocument.Parse(operations);
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() is < 1 or > 100)
                throw new CadFault("INVALID_PLAN", "Expected 1..100 operations");
            plan = json.RootElement.Clone();
        }

        string? python = Environment.GetEnvironmentVariable("CAD_MCP_PYTHON");
        if (string.IsNullOrWhiteSpace(python) && !OperatingSystem.IsWindows()) python = "python3";
        else if (string.IsNullOrWhiteSpace(python) || !Path.IsPathFullyQualified(python) || !File.Exists(python))
            throw new CadFault("DXF_BACKEND_MISSING", "Set CAD_MCP_PYTHON to an absolute Python executable with ezdxf 1.4.5");
        var folder = Directory.CreateTempSubdirectory("cad-dxf-");
        try
        {
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder.FullName,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment["XDG_CACHE_HOME"] = folder.FullName;
            start.ArgumentList.Add("-I");
            start.ArgumentList.Add("-c");
            using var reader = new StreamReader(typeof(OfflineDxf).Assembly.GetManifestResourceStream("CadMcp.Host.Resources.dxf.py")!);
            start.ArgumentList.Add(reader.ReadToEnd());
            using var child = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await JsonSerializer.SerializeAsync(child.StandardInput.BaseStream, new { source, operations = plan, units }, Wire.Json, timeout.Token);
                }
                catch (IOException) when (child.HasExited) { }
                finally { child.StandardInput.Close(); }
                await child.WaitForExitAsync(timeout.Token);
                await stderr;
                if (child.ExitCode != 0) throw new CadFault("DXF_FAILED", "Python adapter failed. Check the interpreter and ezdxf installation.");
                using var response = JsonDocument.Parse(await stdout);
                var data = response.RootElement;
                if (data.Text("error") is { } code) throw new CadFault(code, data.Text("message") ?? code);
                var sample = data.Deserialize<DrawingSample>(Wire.Json)!;
                if (output is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    string staging = Path.Combine(Path.GetDirectoryName(output)!, Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        File.Copy(Path.Combine(folder.FullName, "output.dxf"), staging);
                        File.Move(staging, output);
                    }
                    finally { File.Delete(staging); }
                }
                return sample;
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            }
        }
        finally { folder.Delete(true); }
    }
}
