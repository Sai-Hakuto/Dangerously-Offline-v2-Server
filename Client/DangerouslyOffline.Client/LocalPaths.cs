namespace DangerouslyOffline.Client;

// Gate for every folder and file path the tools touch: only plain locations on a local disk pass.
// Nothing is created or opened here; the answer describes the file system at the moment of the call.
public static class LocalPaths {
    /// <summary>Absolute form of a folder path, or an <see cref="ArgumentException"/> when it is not a plain local location.</summary>
    public static string Directory(string path) {
        if (LooksRemoteOrEmpty(path)) throw new ArgumentException(AppText.Get("LocalPaths.Text034"));
        var absolute = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && !OnSupportedWindowsVolume(absolute)) throw new ArgumentException(AppText.Get("LocalPaths.Text035"));
        for (var step = absolute; !string.IsNullOrEmpty(step); step = Path.GetDirectoryName(step))
            if (IsExistingLink(step)) throw new ArgumentException(AppText.Get("LocalPaths.Text036"));
        return absolute;
    }

    /// <summary>Absolute form of a file path whose folder passes <see cref="Directory"/> and which is not itself a link.</summary>
    public static string FilePath(string path) {
        var absolute = Path.GetFullPath(path);
        // A bare root has no folder above it: the framework's own argument error is the answer then.
        Directory(Path.GetFullPath(Path.GetDirectoryName(absolute)!));
        if (IsExistingLink(absolute)) throw new ArgumentException(AppText.Get("LocalPaths.Text037"));
        return absolute;
    }

    // Looks at the text exactly as given, so share and device prefixes never reach normalization.
    private static bool LooksRemoteOrEmpty(string? text)
        => string.IsNullOrWhiteSpace(text)
           || text.StartsWith(@"\\", StringComparison.Ordinal)
           || text.StartsWith("//", StringComparison.Ordinal)
           || text.Contains('\0');

    private static bool OnSupportedWindowsVolume(string absolute) {
        var root = Path.GetPathRoot(absolute) ?? "";
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (new DriveInfo(root).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory) return false;
        // A colon past the drive part is alternate data stream syntax.
        return absolute.IndexOf(':', root.Length) < 0;
    }

    private static bool IsExistingLink(string location) {
        if (!File.Exists(location) && !System.IO.Directory.Exists(location)) return false;
        try { return File.GetAttributes(location).HasFlag(FileAttributes.ReparsePoint); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
