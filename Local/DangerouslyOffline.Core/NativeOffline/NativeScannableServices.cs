using System.Globalization;
using DangerouslyOffline.Client;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// Claimable POI scans (GET scannable/info, PUT scannable/scan), stable host only. Official evidence: full-20261029-213852, tourist beacon
/// CD-33 8748 (bodysiteId 700297, groupName TouristBeacon), 19:03 UTC:
/// <list type="bullet">
/// <item>GET scannable/info?bodysiteId&amp;groupName before the scan answered 204 with an empty body.</item>
/// <item>PUT scannable/scan (same + language, empty body) answered 200 <c>{"result":"OK","scannables":{"&lt;id&gt;":[{bodysite_id, groupname,
/// commander_id, expiry, claimed:"1", tip:"0"}]},"discoveredBodySites":[],"codexArchives":[{id, subject, body, originSystemAddress,
/// originSystemName, new:true}],"credits","debt"}</c>. Ids and flags are strings; expiry is the server time of the scan + 14 days as
/// "yyyy-MM-dd HH:mm:ss" UTC; subject/body are lowercase hex of UTF-8.</item>
/// <item>The next GET inbox held the archive as a mail (date = the scan time, from = the subject text, subject/body hex, originSystemAddress)
/// and GET development listed it under "tourist" with time = the scan time (NativeAuxiliaryServices).</item>
/// <item>Archive id = bodysiteId × 4096: 700297 → 2868416512, and the two older captured tourist archives fit the same rule (2868822016 and
/// 2868281344 are bodysite 700396 and 700264, the numbers their texts quote as "0396" and "0264").</item>
/// </list>
/// LOCAL POLICY (not captured): info answers 200 <c>{"scannables":{...}}</c> (the scan reply's member, the only reply key in the client
/// strings) while the commander's scan is unexpired, 204 otherwise; a repeat scan before expiry answers the stored record with no archive
/// and no mail; an archive and its mail are created once per beacon; other groups record the scan without an archive. Beacon texts come
/// from a private table (<see cref="NativeTouristBeaconTexts"/>, captured texts only); a beacon without a captured text gets a generic
/// English text.
/// </summary>
internal static class NativeScannableServices
{
    internal const string Info="/2.0/elite/scannable/info",Scan="/2.0/elite/scannable/scan",TouristBeacon="TouristBeacon";
    internal const long ExpirySeconds=14*86400;
    /// <summary>Largest body-site id whose archive id (× 4096) fits an unsigned 64-bit value.</summary>
    internal const ulong MaximumBodySite=ulong.MaxValue>>12;

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clock,
        NativeTouristBeaconTexts? texts=null,Func<ulong,string?>? systemName=null)
    {
        if(path is not(Info or Scan))return null;
        NativeProfileData.OwnCommander(account,query);
        NativeProfileData.NoBody(body);
        var site=BodySite(query);var group=Group(query);
        var ledger=account.NativeScannables;
        if(path==Info)
        {
            NativeProfileData.Verb(method,"GET");
            return ledger.Active(site,group,clock()) is {} active?NativeDataReply.Json(new JsonObject{["scannables"]=Scannables(account,active)}):new(204,"");
        }
        NativeProfileData.Verb(method,"PUT");
        // No language on the scan: the game's language as last seen (NativeGameLanguage; English when never seen).
        var language=query.TryGetValue("language",out var requested)?Language(requested):NativeGameLanguage.Of(account);
        NativeCombatServices.RequireAlive(account);
        var save=NativeStationModel.Current(account);
        var now=clock();
        NativeMegashipFamily.NoteScan(account,site,group,save.Profile.CurrentSystem);
        var archives=new JsonArray();
        if(ledger.Active(site,group,now) is {} repeat)return Reply(account,save,repeat,archives);
        var record=new NativeScannableRecord{BodySiteId=site,GroupName=group,ScannedUnix=now,ExpiryUnix=checked(now+ExpirySeconds)};
        NativeCodexArchiveEntry? archive=null;
        if(group==TouristBeacon&&ledger.Archives.All(value=>value.Id!=ArchiveId(site)))
        {
            var system=save.Profile.CurrentSystem;
            var text=texts?.Find(site,language);
            // The captured name only when the table entry names the current system; else the pack's name (one address, one name).
            var name=text is {SystemName.Length:>0}&&text.SystemAddress==system?text.SystemName:systemName?.Invoke(system)??"";
            var (subject,content)=text is null?Generic(site,name):(text.Subject,text.Body);
            archive=new(){Id=ArchiveId(site),Time=now,Subject=subject,Body=content,OriginSystemAddress=system,OriginSystemName=name};
            var mail=NativeInboxMessage.Create(save.Inbox,now,0,subject,content) with{From=subject,OriginSystemAddress=system};
            try{NativeInboxMessage.Validate([mail]);}
            catch(ArgumentException){throw new NativeDataException(409,"The beacon text cannot be stored as an inbox message.");}
            IReadOnlyList<NativeInboxMessage> inbox;
            try{inbox=NativeInboxMessage.Prepend(save.Inbox,mail);}catch(ArgumentException){throw new NativeDataException(413,"The inbox cannot hold the beacon message.");}
            NativeStationModel.Commit(account,save with{Inbox=inbox});
            save=NativeStationModel.Current(account);
            archives.Add(new JsonObject{["id"]=archive.Id,["subject"]=NativeInboxMessage.Hex(subject),["body"]=NativeInboxMessage.Hex(content),
                ["originSystemAddress"]=system,["originSystemName"]=name,["new"]=true});
        }
        // The ledger changes only after the save commit succeeded; the enclosing StateStore transaction persists both.
        ledger.Record(record,archive);
        return Reply(account,save,record,archives);
    }

    internal static ulong ArchiveId(ulong site)=>site<<12;
    /// <summary>LOCAL POLICY text for a beacon without a captured text. The first body line follows the captured form ("... 0297": the
    /// body-site id modulo 10000, four digits); nothing else of the official text is reproduced.</summary>
    internal static (string Subject,string Body) Generic(ulong site,string systemName)=>
        (systemName.Length>0?systemName+" tourist beacon":"Tourist beacon",
            "Tourist attraction "+(site%10000).ToString("D4",CultureInfo.InvariantCulture)+"\n\nNo description of this site is recorded on this private server.");

    private static NativeDataReply Reply(AccountState account,NativeCommanderSave save,NativeScannableRecord record,JsonArray archives)=>
        NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["scannables"]=Scannables(account,record),["discoveredBodySites"]=new JsonArray(),["codexArchives"]=archives,
            ["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,
        });
    private static JsonObject Scannables(AccountState account,NativeScannableRecord record)=>new()
    {
        [record.BodySiteId.ToString(CultureInfo.InvariantCulture)]=new JsonArray(new JsonObject
        {
            ["bodysite_id"]=record.BodySiteId.ToString(CultureInfo.InvariantCulture),["groupname"]=record.GroupName,
            ["commander_id"]=account.NativeUserId.ToString(CultureInfo.InvariantCulture),
            ["expiry"]=DateTimeOffset.FromUnixTimeSeconds(record.ExpiryUnix).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture),
            ["claimed"]="1",["tip"]="0",
        })
    };
    private static ulong BodySite(IReadOnlyDictionary<string,string> query)=>
        ulong.TryParse(NativeProfileData.Field(query,"bodysiteId"),NumberStyles.None,CultureInfo.InvariantCulture,out var site)&&site is not 0 and <=MaximumBodySite
            ?site:throw new NativeDataException(400,"Invalid native field: bodysiteId");
    /// <summary>Any text up to the stored bound (group names may be localized); control characters are refused.</summary>
    private static string Group(IReadOnlyDictionary<string,string> query)=>
        NativeProfileData.Field(query,"groupName") is {Length:>0 and <=NativeScannableLedger.MaximumGroup} group&&!group.Any(char.IsControl)
            ?group:throw new NativeDataException(400,"Invalid native field: groupName");
    private static string Language(string text)=>
        text.Length<=16&&text.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_')?text:throw new NativeDataException(400,"Invalid native field: language");
}

/// <summary>Scannable claims and the codex archive entries they created (not part of the savegame); older state files load an empty ledger.</summary>
public sealed class NativeScannableLedger
{
    internal const int RecordCapacity=1024,ArchiveCapacity=4096,MaximumGroup=128,MaximumSubject=NativeInboxMessage.MaximumShortText,
        MaximumBody=NativeInboxMessage.MaximumText,MaximumSystemName=256;
    /// <summary>Largest unix second DateTimeOffset can format (9999-12-31); a larger stored time is refused on load.</summary>
    internal const long MaximumUnix=253_402_300_799;
    /// <summary>One record per (body site, group), oldest scan first.</summary>
    public List<NativeScannableRecord> Records{get;set;}=[];
    /// <summary>Codex archive entries, oldest first (development lists them in this order).</summary>
    public List<NativeCodexArchiveEntry> Archives{get;set;}=[];

    internal NativeScannableRecord? Active(ulong site,string group,long now)=>
        Records.FirstOrDefault(value=>value.BodySiteId==site&&value.GroupName==group&&value.ExpiryUnix>now);
    internal void Record(NativeScannableRecord record,NativeCodexArchiveEntry? archive)
    {
        Records.RemoveAll(value=>value.BodySiteId==record.BodySiteId&&value.GroupName==record.GroupName);
        Records.Add(record);
        if(Records.Count>RecordCapacity)Records.RemoveRange(0,Records.Count-RecordCapacity);
        if(archive is null)return;
        Archives.Add(archive);
        if(Archives.Count>ArchiveCapacity)Archives.RemoveRange(0,Archives.Count-ArchiveCapacity);
    }
    internal static bool Valid(NativeScannableLedger? ledger)=>ledger is {Records:{} records,Archives:{} archives}
        &&records.Count<=RecordCapacity&&archives.Count<=ArchiveCapacity
        &&records.All(value=>value is {BodySiteId:not 0 and <=NativeScannableServices.MaximumBodySite,GroupName:{Length:>0 and <=MaximumGroup}}
            &&value.ScannedUnix>=0&&value.ExpiryUnix>=value.ScannedUnix&&value.ExpiryUnix<=MaximumUnix&&!value.GroupName.Any(char.IsControl))
        &&records.Select(value=>(value.BodySiteId,value.GroupName)).Distinct().Count()==records.Count
        &&archives.All(value=>value is {Id:not 0,OriginSystemAddress:not 0,Subject:not null,Body:not null,OriginSystemName:not null}&&value.Time is >=0 and <=MaximumUnix
            &&value.Subject.Length<=MaximumSubject&&value.Body.Length<=MaximumBody&&value.OriginSystemName.Length<=MaximumSystemName)
        &&archives.Select(value=>value.Id).Distinct().Count()==archives.Count;
}
public sealed class NativeScannableRecord
{
    public ulong BodySiteId{get;set;}
    public string GroupName{get;set;}="";
    public long ScannedUnix{get;set;}
    public long ExpiryUnix{get;set;}
}
/// <summary>One codex archive entry (captured development item: id, time, subject, body, originSystemAddress, originSystemName); plain text.</summary>
public sealed class NativeCodexArchiveEntry
{
    public ulong Id{get;set;}
    public long Time{get;set;}
    public string Subject{get;set;}="";
    public string Body{get;set;}="";
    public ulong OriginSystemAddress{get;set;}
    public string OriginSystemName{get;set;}="";
}

/// <summary>
/// Private tourist-beacon text table (EDO_TOURIST_BEACONS = path of an edo-tourist-beacons/1 JSON file kept outside Git, built from captured
/// official archives): <c>{"format":"edo-tourist-beacons/1","beacons":[{bodysiteId, systemAddress, systemName, language, subject, body}]}</c>
/// with plain-text subject/body. Unset, unreadable or invalid: no table (every beacon gets the generic text); an invalid file is reported
/// once and retried after <see cref="RetrySeconds"/>.
/// </summary>
internal sealed class NativeTouristBeaconTexts
{
    internal const string Variable="EDO_TOURIST_BEACONS",Format="edo-tourist-beacons/1";
    internal const long RetrySeconds=30;
    private const int MaximumFile=8*1024*1024,MaximumEntries=16384;
    internal sealed record Entry(ulong BodySiteId,ulong SystemAddress,string SystemName,string Language,string Subject,string Body);
    private readonly string? path;
    private readonly Func<long> clock;
    private IReadOnlyDictionary<ulong,Entry[]>? loaded;
    private long nextAttempt=long.MinValue;

    internal NativeTouristBeaconTexts(string? path,Func<long>? clock=null)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    internal static NativeTouristBeaconTexts FromEnvironment()=>new(Environment.GetEnvironmentVariable(Variable));

    /// <summary>The beacon's text in the requested language. Otherwise a Russian request gets the first text; any other request (owner 2026-11-13:
    /// English is primary, the English game font has no Cyrillic) the English text, else the first text without Cyrillic, else null (the caller's
    /// generic English text). Null when the table has none.</summary>
    internal Entry? Find(ulong site,string language)
    {
        if(Table() is not {} table||!table.TryGetValue(site,out var entries))return null;
        if(entries.FirstOrDefault(value=>string.Equals(value.Language,language,StringComparison.OrdinalIgnoreCase)) is {} exact)return exact;
        // Regional forms (ru-RU, ru_RU, en-GB) match their base language before any fallback.
        var code=NativeNewsLanguage.Normalize(language);
        if(NativeNewsLanguage.Known(language) is {} known&&entries.FirstOrDefault(value=>NativeNewsLanguage.Known(value.Language)==known) is {} regional)return regional;
        if(code=="ru")return entries[0];
        return entries.FirstOrDefault(value=>NativeNewsLanguage.Known(value.Language)=="en")
            ??entries.FirstOrDefault(value=>!NativeNewsLanguage.Cyrillic(value.Subject+value.Body+value.SystemName));
    }
    private IReadOnlyDictionary<ulong,Entry[]>? Table()
    {
        if(loaded is not null||path is null)return loaded;
        var now=clock();
        if(now<nextAttempt)return null;
        try{loaded=Parse(File.ReadAllBytes(path));}
        // Any malformed file (missing member, wrong JSON kind, out-of-range number) leaves the table off; only OOM escapes.
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            nextAttempt=now+RetrySeconds;
            OfflineDiagnostics.Current?.Write("warning","scannable","beacons.unavailable","Tourist beacon text table is invalid; generic texts are served.",exception:error);
        }
        return loaded;
    }
    internal static IReadOnlyDictionary<ulong,Entry[]> Parse(byte[] content)
    {
        if(content.Length>MaximumFile)throw new InvalidDataException("Tourist beacon text table exceeds its bound.");
        using var document=JsonDocument.Parse(content);
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format
            ||!root.TryGetProperty("beacons",out var beacons)||beacons.ValueKind!=JsonValueKind.Array||beacons.GetArrayLength()>MaximumEntries)
            throw new InvalidDataException("Tourist beacon text table has an unsupported shape.");
        var entries=new List<Entry>();
        foreach(var item in beacons.EnumerateArray())
        {
            var entry=new Entry(item.GetProperty("bodysiteId").GetUInt64(),item.GetProperty("systemAddress").GetUInt64(),item.GetProperty("systemName").GetString()??"",
                item.GetProperty("language").GetString()??"",item.GetProperty("subject").GetString()??"",item.GetProperty("body").GetString()??"");
            if(entry.BodySiteId is 0 or >NativeScannableServices.MaximumBodySite||entry.SystemAddress==0||entry.Language.Length>16
                ||entry.Subject.Length is 0 or >NativeScannableLedger.MaximumSubject||entry.Body.Length>NativeScannableLedger.MaximumBody
                ||entry.SystemName.Length>NativeScannableLedger.MaximumSystemName||entry.Subject.Any(char.IsControl)||entry.SystemName.Any(char.IsControl)
                ||entry.Body.Any(c=>char.IsControl(c)&&c is not('\n' or '\r' or '\t')))
                throw new InvalidDataException("Tourist beacon text table holds an invalid entry.");
            entries.Add(entry);
        }
        return entries.GroupBy(value=>value.BodySiteId).ToDictionary(group=>group.Key,group=>group.ToArray());
    }
}
