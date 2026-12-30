using Microsoft.Win32;

namespace CadMcp.Core;

/// <summary>Synced folders may be read as references, but are never CAD workspaces or mutation destinations.</summary>
public static class LocalWorkPolicy
{
    public static string DefaultWorkspace => Wire.DataDirectory("workspace");
    public static bool IsOneDrive(string path, IEnumerable<string>? knownRoots = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        bool Under(string candidate, string root)
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
            return candidate.Equals(normalized, StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        string[] roots = (knownRoots ?? OneDriveRoots()).Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
        bool Synced(string candidate) => candidate.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase))
            || roots.Any(root => Under(candidate, root));
        if (Synced(full)) return true;
        try { if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0 && new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } fileTarget && Synced(fileTarget.FullName)) return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { throw new CadFault("WORKSPACE_PATH_UNVERIFIED", "Cannot verify workspace file link: " + e.Message); }
        // Resolve directory junctions too: a local-looking alias must not bypass the synced-root guard.
        for (var directory = new DirectoryInfo(File.Exists(full) ? Path.GetDirectoryName(full)! : full); directory is not null; directory = directory.Parent)
        {
            try { if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0 && directory.ResolveLinkTarget(returnFinalTarget: true) is { } target && Synced(target.FullName)) return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { throw new CadFault("WORKSPACE_PATH_UNVERIFIED", "Cannot verify workspace junction: " + e.Message); }
        }
        return false;
    }
    public static void RequireLocal(string path)
    {
        if (IsOneDrive(path)) throw new CadFault("ONEDRIVE_WORKSPACE_BLOCKED", "Editing in OneDrive is disabled. Save a local DWG outside OneDrive and select a local agent working folder. Reference files may still be read.");
    }
    private static IEnumerable<string> OneDriveRoots()
    {
        var roots = new List<string>();
        foreach (string name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } root) roots.Add(root);
        if (OperatingSystem.IsWindows())
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            if (accounts is not null)
                foreach (string name in accounts.GetSubKeyNames())
                { using var account = accounts.OpenSubKey(name); if (account?.GetValue("UserFolder") is string root) roots.Add(root); }
        }
        return roots;
    }
}
