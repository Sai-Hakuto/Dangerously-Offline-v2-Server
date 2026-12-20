using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The wallet's monthly side journal (TERMINAL-API.md 3.1, phase S2): rows older than the newest <see cref="NativeWalletPolicy.StateRows"/> leave
/// <c>state.json</c> for <c>{workspace}/wallet-journal/{account}/{yyyy-MM}.jsonl</c>, one row per line in the state file's compact form.
/// <para>Writes are atomic per file: the whole month file is rewritten to a temporary file and replaced (the store's commit helper), so a crash
/// leaves either the old or the new file. Rows are written BEFORE the state commit that drops them, so a failed commit leaves them in both, never a
/// loss; the next spill skips the seqs a month file already holds, and readers keep the state's rows and only journal rows older than the state's
/// oldest seq.</para>
/// <para>Bounds (POLICY): <see cref="MonthsKept"/> month files per account (older files are deleted), <see cref="FileCap"/> bytes per file (the
/// oldest lines of a full file are dropped, logged). A line that does not parse is skipped and logged once per read.</para>
/// </summary>
public sealed class NativeWalletJournal
{
    public const int MonthsKept=24;
    public const long FileCap=4*1024*1024;
    internal const string Folder="wallet-journal";
    private readonly string root;
    public NativeWalletJournal(string workspace)=>root=Path.Combine(workspace,Folder);

    private static bool SafeAccount(string account)=>account.Length is >0 and <=64&&account.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_');
    private string Directory(string account)=>SafeAccount(account)?Path.Combine(root,account):throw new InvalidDataException("Invalid wallet journal account id.");
    internal static string Month(long unix){var d=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;return d.ToString("yyyy-MM",CultureInfo.InvariantCulture);}

    /// <summary>Appends rows (oldest first) to their month files. Throws IOException/UnauthorizedAccessException on a write failure (the caller keeps
    /// the rows in state).</summary>
    internal void Append(string account,IReadOnlyList<NativeWalletRow> rows)
    {
        if(rows.Count==0)return;
        var directory=Directory(account);
        System.IO.Directory.CreateDirectory(directory);
        foreach(var month in rows.GroupBy(row=>Month(row.Utc)))
        {
            var path=Path.Combine(directory,month.Key+".jsonl");
            var existing=File.Exists(path)?File.ReadAllBytes(path):[];
            // A spill whose state commit failed (or was refused) is spilled again by the next commit: rows whose seq the file already holds are not
            // written twice (Fable audit 2026-11-12).
            var written=Seqs(existing);
            var fresh=month.Where(row=>!written.Contains(row.Seq)).ToList();
            if(fresh.Count==0)continue;
            var added=new MemoryStream();
            if(existing.Length>0&&existing[^1]!=(byte)'\n')added.WriteByte((byte)'\n'); // a torn tail stays an isolated (skipped) line
            foreach(var row in fresh){JsonSerializer.Serialize(added,row,Wire.Json);added.WriteByte((byte)'\n');}
            var content=new byte[existing.Length+added.Length];
            existing.CopyTo(content,0);added.ToArray().CopyTo(content,existing.Length);
            var start=0;
            if(content.Length>FileCap)
            {
                // Drop whole lines from the start until the file fits the cap.
                start=content.Length-(int)FileCap;
                var newline=Array.IndexOf(content,(byte)'\n',start);
                start=newline<0?content.Length:newline+1;
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","journal.capped","A wallet journal month file reached its size cap; its oldest lines were dropped.",
                    new Dictionary<string,string?>{["account"]=account,["month"]=month.Key,["droppedBytes"]=start.ToString(CultureInfo.InvariantCulture)});
            }
            var temporary=path+"."+Wire.Id()+".tmp";
            try
            {
                using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(content,start,content.Length-start);file.Flush(flushToDisk:true);}
                StateStore.Commit(temporary,path);
            }
            finally{if(File.Exists(temporary)){File.Delete(temporary);}}
            var backup=path+".bak";if(File.Exists(backup))File.Delete(backup);
        }
        foreach(var old in Months(directory).Skip(MonthsKept))File.Delete(Path.Combine(directory,old+".jsonl"));
    }

    /// <summary>The seqs of a month file's parseable rows (a line that does not parse is skipped, as the reader does).</summary>
    private static HashSet<ulong> Seqs(byte[] content)
    {
        var seqs=new HashSet<ulong>();
        for(var start=0;start<content.Length;)
        {
            var end=Array.IndexOf(content,(byte)'\n',start);if(end<0)end=content.Length;
            if(end>start)
                try{if(JsonSerializer.Deserialize<NativeWalletRow>(content.AsSpan(start,end-start),Wire.Json) is {Seq:>0} row)seqs.Add(row.Seq);}
                catch(JsonException){}
            start=end+1;
        }
        return seqs;
    }
    /// <summary>Month names present, newest first.</summary>
    private static IEnumerable<string> Months(string directory)=>System.IO.Directory.Exists(directory)
        ?System.IO.Directory.EnumerateFiles(directory,"*.jsonl").Select(file=>Path.GetFileNameWithoutExtension(file)!)
            .Where(name=>name.Length==7&&DateTime.TryParseExact(name,"yyyy-MM",CultureInfo.InvariantCulture,DateTimeStyles.None,out _)).OrderByDescending(name=>name,StringComparer.Ordinal)
        :[];

    /// <summary>The journal's rows with a seq below <paramref name="below"/>, newest first, each seq once. Corrupt lines are skipped and logged.</summary>
    internal IEnumerable<NativeWalletRow> ReadNewestFirst(string account,ulong below)
    {
        if(!SafeAccount(account))yield break;
        var directory=Path.Combine(root,account);var seen=new HashSet<ulong>();
        foreach(var month in Months(directory))
        {
            string[] lines;
            try{lines=File.ReadAllLines(Path.Combine(directory,month+".jsonl"),Encoding.UTF8);}
            catch(Exception error)when(error is UnauthorizedAccessException or IOException)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","journal.unreadable","A wallet journal month file could not be read; it is skipped.",
                    new Dictionary<string,string?>{["account"]=account,["month"]=month},error);
                continue;
            }
            var rows=new List<NativeWalletRow>();var corrupt=0;
            foreach(var line in lines)
            {
                if(line.Length==0)continue;
                try
                {
                    if(JsonSerializer.Deserialize<NativeWalletRow>(line,Wire.Json) is {Seq:>0,Amount:not 0} row&&NativeWallet.Kinds.Contains(row.Kind)&&NativeWallet.Categories.Contains(row.Category))rows.Add(row);
                    else corrupt++;
                }
                catch(JsonException){corrupt++;}
            }
            if(corrupt>0)
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","journal.corrupt","Wallet journal lines that do not parse were skipped.",
                    new Dictionary<string,string?>{["account"]=account,["month"]=month,["lines"]=corrupt.ToString(CultureInfo.InvariantCulture)});
            foreach(var row in rows.OrderByDescending(row=>row.Seq))
                if(row.Seq<below&&seen.Add(row.Seq))yield return row;
        }
    }
}
