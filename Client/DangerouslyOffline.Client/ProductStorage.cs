namespace DangerouslyOffline.Client;

/// <summary>Resolve once per process so a failed move never splits a running session across two roots.</summary>
public static class ProductStorage
{
    public const string LegacyName = "DangerouslyOfflineAlphaPreview";
    public const string ProductName = "DangerouslyOfflineAlpha";
    public static string Parent => Environment.GetEnvironmentVariable("DANGEROUSLYOFFLINE_DATA_HOME")
        ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly Lazy<string> Selected = new(() => Resolve(Parent, Directory.Move, Console.Error.WriteLine));
    public static string Root => Selected.Value;

    public static string Resolve(string parent, Action<string, string> move, Action<string> log)
    {
        if (!Path.IsPathFullyQualified(parent)) throw new IOException("Local application data requires an absolute directory.");
        var legacy = Path.Combine(parent, LegacyName);
        var current = Path.Combine(parent, ProductName);
        // Directory.Exists also returns false on access errors. Never bootstrap a fresh
        // profile merely because the legacy tree could not be inspected.
        FileAttributes attributes;
        try { attributes = File.GetAttributes(legacy); }
        catch (FileNotFoundException) { return current; }
        catch (DirectoryNotFoundException) { return current; }
        catch (UnauthorizedAccessException)
        {
            log("Cannot inspect the legacy folder. Data migration deferred.");
            return Directory.Exists(current) ? current : legacy;
        }
        if (Directory.Exists(current))
        {
            log("Both data folders exist. Using DangerouslyOffline and leaving the legacy folder untouched.");
            return current;
        }
        try
        {
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Legacy data path is a file.");
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Legacy data folder is a link.");
            move(legacy, current);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A second process may have completed the rename since our first check.
            if (Directory.Exists(current)) return current;
            if (!Directory.Exists(legacy)) throw;
            log($"Data migration deferred ({error.GetType().Name}). Using the legacy folder for this run.");
            return legacy;
        }
        log("Moved preview data to DangerouslyOfflineAlpha.");
        return current;
    }

    // Old server.json files store absolute paths. Leave their bytes intact for rollback.
    public static string Rebase(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(root) != ProductName) return path;
        var legacy = Path.Combine(Path.GetDirectoryName(root)!, LegacyName);
        // A later rollback copy must not silently redirect the current configuration
        // back into a second tree. The caller only rebases the current default config.
        var relative = Path.GetRelativePath(legacy, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return path;
        return Path.GetFullPath(relative, root);
    }
}
