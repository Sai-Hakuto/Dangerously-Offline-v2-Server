namespace DangerouslyOffline.Client;

/// <summary>The marker remains authoritative even if its contents are incomplete.</summary>
public static class WorkspaceOwnership
{
    /// <summary>The marker name written when a workspace is handed over to a server.</summary>
    public const string MovedMarker="MOVED-TO-SERVER.txt";
    /// <summary>Any entry matching this pattern blocks the workspace, so markers written under an earlier name keep blocking it.</summary>
    public const string MovedMarkerPattern="MOVED-TO-*.txt";
    public static void RequireLocal(string directory)
    {
        var root=LocalPaths.Directory(directory);
        if(!Directory.Exists(root))return;
        bool moved;
        try { moved=Directory.EnumerateFileSystemEntries(root,MovedMarkerPattern,SearchOption.TopDirectoryOnly).Any(); }
        catch(Exception e) when(e is UnauthorizedAccessException or IOException)
        {
            // Fail closed: a folder that cannot be listed cannot be proven local (a marker may be there).
            throw new InvalidDataException("Рабочую папку нельзя прочитать, поэтому нельзя проверить, что владение не передано. Запуск и запись заблокированы.",e);
        }
        if(moved)
            throw new InvalidDataException("Владение рабочей папкой передано. Запуск и запись заблокированы до проверенного возврата владения.");
    }
}
