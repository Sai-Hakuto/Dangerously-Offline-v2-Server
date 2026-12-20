using System.Text;

namespace DangerouslyOffline.Client;

/// <summary>
/// The navigator's file readers (pure file I/O, tested with temp files): Status.json and the newest Journal.*.log of the TEST profile's saved-games folder.
/// Status: a file older than <c>notBefore</c> (written by an earlier session) counts as absent; a half-written file keeps the previous read; "fresh" = the last
/// successful read is younger than <see cref="NavigatorStatus.StaleMilliseconds"/>. Journal: the file present at start is read from its end, a newer file
/// from its start; only <see cref="NavigatorEvent"/> lines are returned (parsed fields only, never the raw line).
/// </summary>
public sealed class NavigatorFiles(string savedGamesDirectory,DateTime notBeforeUtc)
{
    private readonly string statusPath=Path.Combine(savedGamesDirectory,"Status.json");
    private NavigatorStatus last=NavigatorStatus.Missing;
    private long lastReadAt=long.MinValue;
    private string? journal;
    private long position;
    private readonly StringBuilder partial=new();

    public static string SavedGames(string profileRoot)=>Path.Combine(profileRoot,"SavedGames","Frontier Developments","Elite Dangerous");

    /// <summary>Status.json now (<paramref name="now"/> = the caller's millisecond clock).</summary>
    public NavigatorStatus ReadStatus(long now)
    {
        try
        {
            var info=new FileInfo(statusPath);
            if(info.Exists&&info.LastWriteTimeUtc>=notBeforeUtc&&info.Length is >=2 and <=65_536)
            {
                using var stream=new FileStream(statusPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                using var reader=new StreamReader(stream,Encoding.UTF8);
                if(NavigatorStatus.Parse(reader.ReadToEnd()) is {} parsed){last=parsed;lastReadAt=now;}
            }
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
        if(!last.Read)return NavigatorStatus.Missing;
        return last with{Fresh=now-lastReadAt<=NavigatorStatus.StaleMilliseconds};
    }

    /// <summary>The navigator events appended to the newest journal since the last call.</summary>
    public IReadOnlyList<NavigatorEvent> ReadEvents()
    {
        var events=new List<NavigatorEvent>();
        string? newest=null;
        try{foreach(var file in Directory.EnumerateFiles(savedGamesDirectory,"Journal.*.log"))if(newest is null||string.CompareOrdinal(file,newest)>0)newest=file;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return events;}
        if(newest is null)return events;
        try
        {
            using var stream=new FileStream(newest,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(newest!=journal){position=journal is null?stream.Length:0;journal=newest;partial.Clear();}
            if(stream.Length<position)position=0;
            if(stream.Length==position)return events;
            stream.Position=position;
            var buffer=new byte[(int)Math.Min(stream.Length-position,1<<20)];
            var read=stream.Read(buffer,0,buffer.Length);
            position+=read;
            partial.Append(Encoding.UTF8.GetString(buffer,0,read));
            var text=partial.ToString();var end=text.LastIndexOf('\n');
            if(end<0)return events;
            partial.Clear().Append(text,end+1,text.Length-end-1);
            foreach(var line in text[..end].Split('\n'))
                if(NavigatorEvent.Parse(line.TrimEnd('\r')) is {} e)events.Add(e);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
        return events;
    }
}
