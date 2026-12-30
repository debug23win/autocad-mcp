using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CadMcp.Providers;

public static class InstalledCodex
{
    private static readonly ConcurrentDictionary<string,(long Size,long Time,Version Version)> Cache=new(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> Candidates(string local,string home,IEnumerable<string> path)
    {
        yield return Path.Combine(local,"Programs","OpenAI","Codex","bin","codex.exe");
        yield return Path.Combine(home,".local","bin","codex.exe");
        var bin=Path.Combine(local,"OpenAI","Codex","bin");
        string[] desktop=[];
        try
        {
            if(Directory.Exists(bin))desktop=Directory.EnumerateFiles(bin,"codex.exe",new EnumerationOptions{
                RecurseSubdirectories=true,MaxRecursionDepth=5,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint
            }).Take(32).ToArray();
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){ }
        foreach(var file in desktop)yield return file;
        foreach(var entry in path)
        {
            var dir=entry.Trim().Trim('"');
            if(!Path.IsPathFullyQualified(dir) || dir.StartsWith(@"\\") || dir.StartsWith("//",StringComparison.Ordinal))continue;
            yield return Path.Combine(dir,"codex.exe");
            // Resolve npm's native payload directly. Do not run a shell or a .cmd script.
            string package=Path.Combine(dir,"node_modules","@openai","codex");
            foreach(var root in new[]{package,Path.Combine(package,"node_modules","@openai","codex-win32-x64")})
                yield return Path.Combine(root,"vendor","x86_64-pc-windows-msvc","codex","codex.exe");
        }
    }

    public static Version? ParseVersion(string output) =>
        Version.TryParse(Regex.Match(output,@"(?m)^codex(?:-cli)?\s+(\d+\.\d+\.\d+)(?:[-+]\S+)?\s*$").Groups[1].Value,out var version)?version:null;

    private static async Task<Version?> Probe(string path)
    {
        try
        {
            var file=new FileInfo(path);
            var time=file.LastWriteTimeUtc.Ticks;
            long size=file.Length;
            if(Cache.TryGetValue(path,out var cached)&&cached.Time==time && cached.Size==size)return cached.Version;
            var start=new ProcessStartInfo(path,"--version"){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=file.DirectoryName!,
                RedirectStandardError=true,RedirectStandardOutput=true};
            foreach(var variable in new[]{"OPENAI_API_KEY","ANTHROPIC_API_KEY","PERPLEXITY_API_KEY"})start.Environment.Remove(variable);
            using var child=Process.Start(start);
            if(child==null)return null;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var stdout=child.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr=child.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout,stderr).WaitAsync(timeout.Token).ConfigureAwait(false);
                if(child.ExitCode!=0 || ParseVersion(await stdout.ConfigureAwait(false)) is not {} version)return null;
                Cache[path]=(size,time,version);
                return version;
            }
            catch(OperationCanceledException){ProviderProcess.Stop(child);return null;}
        }
        catch(Exception e) when(e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException){return null;}
    }

    public static string Resolve(string requested)
    {
        if(!OperatingSystem.IsWindows() || !(requested.Equals("codex.exe",StringComparison.OrdinalIgnoreCase)||requested.Equals("codex",StringComparison.OrdinalIgnoreCase)))return requested;
        var paths=Candidates(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Take(32).ToArray();
        var versions=Task.WhenAll(paths.Select(p=>Task.Run(()=>Probe(p)))).GetAwaiter().GetResult();
        return paths.Zip(versions).Where(x=>x.Second!=null).OrderByDescending(x=>x.Second).Select(x=>x.First).FirstOrDefault()
            ?? throw new FileNotFoundException("Codex CLI unavailable. Select an installed codex.exe in CAD MCP settings or use another provider.");
    }
}
