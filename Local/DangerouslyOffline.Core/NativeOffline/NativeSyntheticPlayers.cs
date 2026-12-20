using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Player-made galaxy content played by SYNTHETIC players (stable host only; dispatched before the hot read module):
/// colonisation digests, fleet-carrier map markers, per-system carrier lists and carrier info. Every name and player id
/// comes from the pack's synthetic/ folder, built by build_synthetic_players.py (invented-syllable names, reserved id
/// ranges); no real player data is ever served. Shapes and authored distributions: testing_tools/living-world/backend/SYNTHETIC-PLAYERS.md.
/// <para>Data: &lt;pack&gt;/synthetic, named by the pack manifest key "syntheticPlayersSha256" (sha256 of synthetic/manifest.json);
/// every data file is verified against synthetic/manifest.json before use. Without a pack, without that key, with
/// EDO_SYNTHETIC_PLAYERS=0, or while the data is unreadable, the previous empty answers are served (both digests 204,
/// galaxymap {"systems":[]}, fleetcarrier/system {"carriers":{}}, fleetcarrier/info 404); a failed open is retried after
/// <see cref="RetrySeconds"/>.</para>
/// <para>Memory is bounded: claimed rows and carriers are loaded once (file-size caps), established pages are an LRU of
/// verified response bodies prepared once per synthetic generation and shared by every session (<see cref="NativeDigestCache"/>, keyed by the pack
/// root and the synthetic manifest sha256). Dispatch is serialized by OfflineGameData, so no locking is needed.</para>
/// </summary>
internal sealed class NativeSyntheticPlayers
{
    internal const string Established="/2.0/elite/colonisation/galaxydigest_established_part",Claimed="/2.0/elite/colonisation/galaxydigest_claimed_part",
        GalaxyMap="/2.0/elite/fleetcarrier/galaxymap",CarrierSystem="/2.0/elite/fleetcarrier/system",CarrierInfo="/2.0/elite/fleetcarrier/info";
    internal const string SwitchVariable="EDO_SYNTHETIC_PLAYERS",ManifestKey="syntheticPlayersSha256";
    internal const int PageSize=1000,MaximumPages=1024,MaximumCarriersPerSystem=160;
    internal const long RetrySeconds=30;
    internal const double MaximumRadius=5000;
    private const long MaximumCompressed=16L<<20,MaximumPage=8L<<20,MaximumCarriers=96L<<20,MaximumClaimed=4L<<20;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    // The galaxy-map query is in the native galaxy frame; pack coordinates are Sol-relative. Proven on 123 captured
    // galaxymap replies: x-49985, y-40985, z-24105 places the returned systems around the query centre.
    internal static readonly (double X,double Y,double Z) SolOffset=(49985,40985,24105);
    // Official claimed timeline (899 captured rows): megaship arrival = updated+210 s; construction timeout = beacon + 27 d
    // (DEPLOYED) or updated + 28 d (INITIAL).
    internal const long MegashipDelay=210,ConstructionAfterBeacon=2_332_800,InitialConstruction=2_419_200;
    private static readonly string[] CrewRoles=["captain","commodities","carrierfuel","refuel","repair","rearm","voucherredemption","shipyard",
        "outfitting","blackmarket","exploration","bartender","vistagenomics","pioneersupplies"];
    // Disabled-service salaries as captured (game constants, not player data).
    private static readonly long[] CrewSalaries=[0,0,0,1_500_000,1_500_000,1_500_000,1_850_000,6_500_000,5_000_000,2_000_000,1_850_000,1_750_000,1_500_000,5_000_000];
    private static readonly string[] LoadoutSlots=["Nameplate","PaintJob","EngineColour","HoloMarker","Layout","ATC","FuelTank","FrameShiftDrive","InteriorTheme","SocialSpace"];

    private readonly string? directory;
    private readonly bool disabled;
    private Data? data;
    private long nextAttempt=long.MinValue;
    private string? reportedProblem;
    internal const string EstablishedCacheName="colonisation-established";
    internal Func<long> Clock{get;init;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal Func<NativeCarrierNpcTradeOptions>? TradeOptions{get;set;}
    internal int OpenAttempts{get;private set;}
    internal int PageLoads{get;private set;}

    /// <param name="packDirectory">Economy pack root; null reads EDO_ECONOMY_PACK, "" disables.</param>
    internal NativeSyntheticPlayers(string? packDirectory)
    {
        directory=packDirectory??Environment.GetEnvironmentVariable(NativeStarsystemCatalog.PackVariable);
        disabled=string.IsNullOrEmpty(directory)||Environment.GetEnvironmentVariable(SwitchVariable)=="0";
    }

    /// <summary>The number of pages the digest serves before its 204 (0 without synthetic data): the page after them is where the commander's own colony rows go
    /// (slice 2), so no served page changes.</summary>
    internal int DigestPages(string path)
    {
        if(path is not(Established or Claimed))return 0;
        var source=Open();
        return source is null?0:path==Established?source.EstablishedPages:(source.Claimed.Length+PageSize-1)/PageSize;
    }

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path=="/2.0/elite/user/search"&&NativeContentBuild.LawAndDisorder(account))
            return SearchUsers(account,method,query,body);
        if(path is not(Established or Claimed or GalaxyMap or CarrierSystem or CarrierInfo))return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        switch(path)
        {
            case Established:
            {
                var page=Page(query);var source=Open();
                if(source is null||page>=source.EstablishedPages)return new(204,"");
                return EstablishedPage(source,page) is {} text?new(200,text):new(204,"");
            }
            case Claimed:
            {
                var page=Page(query);var source=Open();
                if(source is null)return new(204,"");
                var start=(long)page*PageSize;
                if(start>=source.Claimed.Length)return new(204,"");
                return new(200,RenderClaimed(source.Claimed.AsSpan((int)start,(int)Math.Min(PageSize,source.Claimed.Length-start)),Clock()));
            }
            case GalaxyMap:
            {
                var values=new double[4];var axes=new[]{"x","y","z","radius"};
                for(var i=0;i<4;i++)
                    if(!double.TryParse(NativeProfileData.Field(query,axes[i]),NumberStyles.Float,CultureInfo.InvariantCulture,out values[i])||!double.IsFinite(values[i]))
                        throw new NativeDataException(400,"Invalid galaxy map query.");
                // The owned carriers (personal, squadron); NPC shuttle carriers (NativeNpcCarriers, POLICY mod) are markers like them.
                var own=(account.NativeFleetCarrier?.Owned??[]).Where(owned=>owned.Coords is {Length:3})
                    .Select(owned=>(owned.SystemAddress,owned.Coords![0],owned.Coords[1],owned.Coords[2]));
                // One marker per system (both owned carriers can stand in one system; official replies list a system once).
                var extra=own.Concat(NpcMapSystems?.Invoke()??[]).DistinctBy(marker=>marker.Item1).ToArray();
                return new(200,RenderGalaxyMap(Carriers(),values[0]-SolOffset.X,values[1]-SolOffset.Y,values[2]-SolOffset.Z,values[3],extra));
            }
            case CarrierSystem:
            {
                if(!query.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var address)
                    ||address==0||address>SystemMask)
                    throw new NativeDataException(400,"Invalid local fleet carrier system address.");
                var carriers=Carriers();
                var list=carriers is not null&&carriers.BySystem.TryGetValue(address,out var found)?found.Select(c=>View(carriers,c)).ToList():[];
                foreach(var owned in NativeCarrierVendor.OwnedViews(account))if(owned.System==address&&list.All(c=>c.Id!=owned.Id))list.Add(owned);
                foreach(var visiting in NpcViews?.Invoke(account,address)??[])if(list.All(c=>c.Id!=visiting.Id))list.Add(visiting);
                return new(200,RenderSystem(list,SystemKey(account,address)));
            }
            default:
            {
                if(!query.TryGetValue("fleetCarrierId",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
                    throw new NativeDataException(400,"Invalid fleet carrier id.");
                // The commander's own carrier (owner view: same members, the commander as owner, LOCAL POLICY values; NativeCarrierVendor).
                if(account.NativeFleetCarrier?.ById(id) is {} mine&&NativeCarrierVendor.OwnedView(account,mine,Clock(),
                    TradeOptions?.Invoke()??NativeCarrierNpcTradeOptions.Default) is {} owned)return new(200,RenderInfo(owned,SystemKey(account,owned.System)));
                // An NPC shuttle carrier (visitor view, NativeNpcCarriers).
                if(NpcView?.Invoke(account,id) is {} visiting)return new(200,RenderInfo(visiting,SystemKey(account,visiting.System)));
                var carriers=Carriers();
                if(carriers is null||!carriers.ById.TryGetValue(id,out var carrier))throw new NativeDataException(404,"No fleet carrier with this id exists in the local galaxy.");
                return new(200,RenderInfo(View(carriers,carrier),SystemKey(account,carrier.System)));
            }
        }
    }

    /// <summary>NPC shuttle carriers parked in a system (fleetcarrier/system visitor views); set by the host. Null: none.</summary>
    internal Func<AccountState,ulong,IReadOnlyList<CarrierView>>? NpcViews{get;set;}
    /// <summary>An NPC shuttle carrier by fleetCarrierId (fleetcarrier/info); set by the host. Null: none.</summary>
    internal Func<AccountState,ulong,CarrierView?>? NpcView{get;set;}
    /// <summary>NPC shuttle carrier systems with coordinates (galaxy map markers); set by the host. Null: none.</summary>
    internal Func<IEnumerable<(ulong System,double X,double Y,double Z)>>? NpcMapSystems{get;set;}

    /// <summary>The synthetic commander pool (carrier owners: invented names, reserved id range), or null while no synthetic data is
    /// usable. NativeSurveyServices draws discoverer, mapper and visitor credit from it (SYNTHETIC-PLAYERS.md).</summary>
    internal IReadOnlyList<Owner>? Commanders()=>Carriers()?.Owners is {Length:>0} owners?owners:null;

    // Capture 2026-12-13: userIds is a CSV of user ids, not commander slots. Display names are lower-case hex UTF-8.
    // Solo exposes only this pilot and synthetic public profiles. There is no private-group directory.
    private NativeDataReply SearchUsers(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var csv=NativeProfileData.Field(query,"userIds");
        var groups=query.GetValueOrDefault("justPrivateGroupEnabled","0");
        if(csv.Length is 0 or >5376||groups is not ("0" or "1"))throw new NativeDataException(400,"Invalid user search.");
        var parts=csv.Split(',');
        if(parts.Length>256)throw new NativeDataException(400,"Too many user ids.");
        var ids=new List<ulong>();
        foreach(var part in parts)
        {
            if(!ulong.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
                throw new NativeDataException(400,"Invalid user id.");
            ids.Add(id);
        }
        var users=new XElement("users");
        if(groups=="0")
        {
            var wanted=ids.ToHashSet();
            var rows=new Dictionary<ulong,(string Name,ulong Squadron)>();
            if(wanted.Contains(account.NativeUserId))
                rows[account.NativeUserId]=(account.NativeSave!.Profile.Name,0);
            if(rows.Count<wanted.Count&&Carriers() is {} set)
                foreach(var owner in set.Owners)
                    if(wanted.Contains(owner.UserId))
                        rows.TryAdd(owner.UserId,(owner.Name,owner.Squadron>=0?set.Squadrons[owner.Squadron].Id:0));
            foreach(var id in ids)
                if(rows.Remove(id,out var row))
                    users.Add(new XElement("item",new XElement("user",id),new XElement("xboxXID"),new XElement("ps4AcctId"),
                        new XElement("ps4OnlineId"),new XElement("displayname",Hex(row.Name)),new XElement("confirmedGroupSize",0),
                        new XElement("numberOfMembers",0),new XElement("lastLogin",0),new XElement("lastLogout",0),new XElement("squadron_id",row.Squadron)));
        }
        return new(200,"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"+new XElement("data",users).ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>Synthetic carriers parked in <paramref name="system"/> (all at body 0, see WriteLocation); 0 without synthetic data.</summary>
    internal int CarrierCount(ulong system)=>Carriers() is {} carriers&&carriers.BySystem.TryGetValue(system,out var list)?list.Length:0;

    /// <summary>True when a synthetic carrier uses <paramref name="callsign"/> (case-insensitive); false without synthetic data.</summary>
    internal bool CallsignInUse(string callsign)
    {
        if(Carriers() is not {} carriers)return false;
        if(callsigns is null||!ReferenceEquals(callsignSource,carriers))
        {
            callsigns=new HashSet<string>(carriers.ById.Values.Select(c=>c.Callsign),StringComparer.OrdinalIgnoreCase);callsignSource=carriers;
        }
        return callsigns.Contains(callsign);
    }
    private HashSet<string>? callsigns;private CarrierSet? callsignSource;

    /// <summary>Pinned native key pair (same rule as NativeCombatServices): the saved key for the current system, else address^1.</summary>
    private static string SystemKey(AccountState account,ulong system)=>account.NativeSave is {} save&&save.Profile.CurrentSystem==system
        ?save.Profile.CurrentSystemKey:NativeSystemKeys.Text(system);

    private static int Page(IReadOnlyDictionary<string,string> query)
    {
        //3464C40 stops the native page task on HTTP 204; pages are requested from 0 upward.
        if(!query.TryGetValue("pageNumber",out var text))return 0;
        if(!int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var page)||page>MaximumPages)
            throw new NativeDataException(400,"Invalid local digest page.");
        return page;
    }

    // ---- data ----------------------------------------------------------------------------------------------------------

    private sealed record ClaimedRow(uint Commander,string Architect,ulong System,bool Initial,long Age,long BeaconDelay,string BeaconSite,
        ulong BodyAddress,ulong? MegashipMarket,int Unused,int InProgress);
    internal sealed record Squadron(ulong Id,string Name,string Tag);
    internal sealed record Owner(ulong CommanderId,ulong UserId,string Name,int Squadron);
    internal sealed record Carrier(ulong Id,ulong MarketId,ulong System,double X,double Y,double Z,int Owner,string Callsign,string VanityName,
        string State,long Arrival,long Version,int Instance,double[] Position,double[] Rotation,int Fuel,long Balance,string Theme,string Docking,
        int Jumps,int[] Loadout,string[] Crew,long[] CrewIds,bool[] CrewFemale);
    internal sealed class CarrierSet
    {
        internal required (string Name,long Id)?[][] Catalogue{get;init;}
        internal required Squadron[] Squadrons{get;init;}
        internal required Owner[] Owners{get;init;}
        internal required Dictionary<ulong,Carrier> ById{get;init;}
        internal required Dictionary<ulong,Carrier[]> BySystem{get;init;}
        internal required (ulong System,double X,double Y,double Z)[] Systems{get;init;}
    }
    private sealed class Data
    {
        internal required string Root{get;init;}
        internal required string ManifestSha256{get;init;}
        internal required IReadOnlyDictionary<string,string> Files{get;init;}
        internal required int EstablishedPages{get;init;}
        internal required int EstablishedPageSize{get;init;}
        internal required ClaimedRow[] Claimed{get;init;}
        internal CarrierSet? Carriers;internal Exception? CarrierError;
    }

    private Data? Open()
    {
        if(disabled)return null;
        if(data is not null)return data;
        var now=Clock();
        if(now<nextAttempt)return null;
        OpenAttempts++;
        try
        {
            var root=Path.Combine(directory!,"synthetic");
            string? expected;
            using(var pack=JsonDocument.Parse(ReadBounded(Path.Combine(directory!,"manifest.json"),1<<20)))
                expected=pack.RootElement.TryGetProperty(ManifestKey,out var key)&&key.ValueKind==JsonValueKind.String?key.GetString():null;
            if(expected is null){nextAttempt=now+RetrySeconds;Report("absent","The economy pack names no synthetic players; empty player content is served.");return null;}
            var manifestBytes=ReadBounded(Path.Combine(root,"manifest.json"),1<<20);
            if(Convert.ToHexStringLower(SHA256.HashData(manifestBytes))!=expected.ToLowerInvariant())
                throw new InvalidDataException("synthetic/manifest.json does not match the pack's "+ManifestKey+".");
            using var manifest=JsonDocument.Parse(manifestBytes);var value=manifest.RootElement;
            if(value.GetProperty("format").GetString()!="edo-synthetic-players/1")throw new InvalidDataException("Unsupported synthetic players manifest.");
            // pageSize = rows per established page (1..1000; the official digest uses 1000, a build may page finer to match the
            // official page count). The claimed digest always pages by PageSize.
            var pageSize=value.GetProperty("pageSize").GetInt32();
            if(pageSize is <1 or >PageSize)throw new InvalidDataException("Invalid synthetic established page size.");
            var pagesCount=value.GetProperty("establishedPages").GetInt32();
            if(pagesCount is <0 or >MaximumPages)throw new InvalidDataException("Invalid synthetic established page count.");
            var files=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var file in value.GetProperty("files").EnumerateObject())
            {
                var hash=file.Value.GetString()??"";
                if(file.Name.Length is <5 or >64||Path.GetFileName(file.Name)!=file.Name||file.Name.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('-' or '.'))
                    ||hash.Length!=64||!hash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Invalid synthetic file entry.");
                files[file.Name]=hash.ToLowerInvariant();
            }
            for(var page=0;page<pagesCount;page++)
                if(!files.ContainsKey(PageFile(page)))throw new InvalidDataException("The synthetic manifest lacks an established page.");
            var opened=new Data{Root=root,ManifestSha256=expected.ToLowerInvariant(),Files=files,EstablishedPages=pagesCount,EstablishedPageSize=pageSize,Claimed=LoadClaimed(root,files)};
            data=opened;reportedProblem=null;
            OfflineDiagnostics.Current?.Write("info","data.authority","synthetic.open","Synthetic player content opened.",
                new Dictionary<string,string?>{["establishedPages"]=pagesCount.ToString(CultureInfo.InvariantCulture),
                    ["establishedPageSize"]=pageSize.ToString(CultureInfo.InvariantCulture),
                    ["claimed"]=opened.Claimed.Length.ToString(CultureInfo.InvariantCulture)});
            return opened;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            nextAttempt=now+RetrySeconds;Report(error.Message,"Synthetic player content is unavailable; empty player content is served and the open is retried.",error);
            return null;
        }
    }

    /// <summary>
    /// A rebuild replaces synthetic/ while the server runs, so files of the open generation stop matching. When the pack
    /// manifest now names a different synthetic manifest, the open data is dropped and the new generation opens after the
    /// retry delay; otherwise the failure belongs to this generation and stays cached.
    /// </summary>
    private void InvalidateIfRebuilt(Data source)
    {
        string? current=null;
        try
        {
            using var pack=JsonDocument.Parse(ReadBounded(Path.Combine(directory!,"manifest.json"),1<<20));
            current=pack.RootElement.TryGetProperty(ManifestKey,out var key)&&key.ValueKind==JsonValueKind.String?key.GetString()?.ToLowerInvariant():null;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException){}
        if(current==source.ManifestSha256||!ReferenceEquals(data,source))return;
        data=null;nextAttempt=Clock()+RetrySeconds;
    }

    private void Report(string problem,string message,Exception? error=null)
    {
        if(problem==reportedProblem)return;
        reportedProblem=problem;
        OfflineDiagnostics.Current?.Write(error is null?"info":"warning","data.authority","synthetic.unavailable",message,
            new Dictionary<string,string?>{["problem"]=problem},error);
    }

    private static string PageFile(int page)=>"established-"+page.ToString("000",CultureInfo.InvariantCulture)+".json.gz";

    private static byte[] Verified(string root,IReadOnlyDictionary<string,string> files,string name,long maximum)
    {
        if(!files.TryGetValue(name,out var expected))throw new InvalidDataException("The synthetic manifest does not list "+name+".");
        var compressed=ReadBounded(Path.Combine(root,name),MaximumCompressed);
        if(Convert.ToHexStringLower(SHA256.HashData(compressed))!=expected)throw new InvalidDataException(name+" does not match the synthetic manifest.");
        using var input=new GZipStream(new MemoryStream(compressed,false),CompressionMode.Decompress);
        using var output=new MemoryStream();
        var buffer=new byte[81920];int read;
        while((read=input.Read(buffer,0,buffer.Length))>0)
        {
            if(output.Length+read>maximum)throw new InvalidDataException(name+" exceeds its decompressed bound.");
            output.Write(buffer,0,read);
        }
        return output.ToArray();
    }

    private static byte[] ReadBounded(string path,long maximum)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(file.Length is <=0||file.Length>maximum)throw new InvalidDataException(Path.GetFileName(path)+" has an invalid length.");
        var bytes=new byte[(int)file.Length];file.ReadExactly(bytes);return bytes;
    }

    private string? EstablishedPage(Data source,int page)
    {
        var generation=NativeDigestCache.Generation(EstablishedCacheName,source.Root+"|"+source.ManifestSha256,source.EstablishedPages);
        if(generation.Page(page) is {} prepared)return prepared.Text();
        string text;
        try
        {
            PageLoads++;
            var bytes=Verified(source.Root,source.Files,PageFile(page),MaximumPage);
            using(var document=JsonDocument.Parse(bytes))
            {
                var rows=document.RootElement;
                if(rows.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("A synthetic established page is not an array.");
                var count=rows.GetArrayLength();
                if(count==0||count>source.EstablishedPageSize||(page<source.EstablishedPages-1&&count!=source.EstablishedPageSize))
                    throw new InvalidDataException("A synthetic established page breaks the manifest's paging contract.");
            }
            text=Encoding.UTF8.GetString(bytes);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            // An unreadable page ends the digest here (204) rather than failing the client's whole page task.
            Report("page "+page.ToString(CultureInfo.InvariantCulture)+": "+error.Message,"A synthetic established page is unreadable; the digest ends before it.",error);
            InvalidateIfRebuilt(source);return null;
        }
        generation.Store(page,NativeDigestCache.Prepare(text,null));
        return text;
    }

    private static ClaimedRow[] LoadClaimed(string root,IReadOnlyDictionary<string,string> files)
    {
        using var document=JsonDocument.Parse(Verified(root,files,"claimed.json.gz",MaximumClaimed));
        var value=document.RootElement;
        if(value.GetProperty("format").GetString()!="edo-synthetic-claimed/1")throw new InvalidDataException("Unsupported synthetic claimed file.");
        var rows=new List<ClaimedRow>();
        foreach(var row in value.GetProperty("rows").EnumerateArray())
        {
            var status=row.GetProperty("status").GetString();
            if(status is not("STATUS_DEPLOYED" or "STATUS_INITIAL"))throw new InvalidDataException("Unknown synthetic claim status.");
            var system=row.GetProperty("starsystem_address").GetUInt64();var bodyAddress=row.GetProperty("initial_station_body_address").GetUInt64();
            var age=row.GetProperty("age").GetInt64();var beacon=row.GetProperty("beaconDelay").GetInt64();
            var site=row.GetProperty("beacon_body_site_ua").GetString()??"";
            if(system is 0 or >SystemMask||(bodyAddress&SystemMask)!=system||age is <0 or >InitialConstruction||beacon is <0 or >InitialConstruction
                ||site.Length is 0 or >256||rows.Count>=1_000_000)throw new InvalidDataException("Invalid synthetic claimed row.");
            var megaship=row.GetProperty("colonisation_megaship_market_id");
            var commander=row.GetProperty("commander_id").GetUInt32();var architect=row.GetProperty("architect_name").GetString()??"";
            if(commander>0xFFFFFF||architect.Length is 0 or >50)throw new InvalidDataException("Invalid synthetic claimed architect.");
            rows.Add(new(commander,architect,system,status=="STATUS_INITIAL",age,beacon,site,bodyAddress,
                megaship.ValueKind==JsonValueKind.Null?null:megaship.GetUInt64(),
                row.GetProperty("has_unused_construction_slots").GetInt32(),row.GetProperty("has_inprogress_construction_slots").GetInt32()));
        }
        return rows.ToArray();
    }

    private CarrierSet? Carriers()
    {
        var source=Open();
        if(source is null||source.CarrierError is not null)return source?.Carriers;
        if(source.Carriers is not null)return source.Carriers;
        try{source.Carriers=LoadCarriers(source.Root,source.Files);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            // A content error is cached for this data generation (no reread per request); the carrier routes stay empty.
            source.CarrierError=error;
            Report("carriers: "+error.Message,"Synthetic carriers are unavailable; carrier routes answer empty.",error);
            InvalidateIfRebuilt(source);
        }
        return source.Carriers;
    }

    /// <summary>
    /// A carrier loadout module of the captured carrier catalogue by name (case-insensitive), with its canonical spelling and game id; null when the
    /// catalogue is unavailable or does not name it (owner/livery resolves the client's lower-case module names through it).
    /// </summary>
    internal (string Name,long Id)? CatalogueModule(string name)
        =>Carriers()?.Catalogue.SelectMany(slot=>slot).FirstOrDefault(module=>module is var (known,_)&&string.Equals(known,name,StringComparison.OrdinalIgnoreCase));
    /// <summary>The synthetic carriers placed in <paramref name="system"/> (as fleetcarrier/system lists them); null when the carrier set is unavailable.</summary>
    internal IReadOnlyList<SyntheticCarrierSite>? CarrierSites(ulong system)
    {
        if(Carriers() is not {} carriers)return null;
        return carriers.BySystem.TryGetValue(system,out var list)
            ?list.Select(c=>new SyntheticCarrierSite(c.Id,c.MarketId,c.Callsign,c.Instance,c.Position,c.Rotation,c.Arrival)).ToArray():[];
    }
    /// <summary>The synthetic carrier records of <paramref name="system"/> (names and docking access for the navigator's list); empty when unavailable.</summary>
    internal IReadOnlyList<Carrier> CarriersIn(ulong system)=>Carriers() is {} carriers&&carriers.BySystem.TryGetValue(system,out var list)?list:[];

    internal static CarrierSet ParseCarriers(byte[] json)
    {
        using var document=JsonDocument.Parse(json);
        var value=document.RootElement;
        if(value.GetProperty("format").GetString()!="edo-synthetic-carriers/1")throw new InvalidDataException("Unsupported synthetic carriers file.");
        var catalogueElement=value.GetProperty("catalogue");
        var catalogue=LoadoutSlots.Select(slot=>catalogueElement.GetProperty(slot).EnumerateArray()
            .Select(option=>option.ValueKind==JsonValueKind.Null?((string,long)?)null:(option[0].GetString()!,option[1].GetInt64())).ToArray()).ToArray();
        var squadrons=value.GetProperty("squadrons").EnumerateArray().Select(s=>new Squadron(s.GetProperty("id").GetUInt64(),
            s.GetProperty("name").GetString()!,s.GetProperty("tag").GetString()!)).ToArray();
        var owners=value.GetProperty("owners").EnumerateArray().Select(o=>new Owner(o.GetProperty("cmdrId").GetUInt64(),o.GetProperty("userId").GetUInt64(),
            o.GetProperty("name").GetString()!,o.GetProperty("squadron").GetInt32())).ToArray();
        if(owners.Any(o=>o.Squadron<-1||o.Squadron>=squadrons.Length))throw new InvalidDataException("A synthetic owner names an unknown squadron.");
        var byId=new Dictionary<ulong,Carrier>();var bySystem=new Dictionary<ulong,List<Carrier>>();
        foreach(var c in value.GetProperty("carriers").EnumerateArray())
        {
            var coords=c.GetProperty("coords");var loadout=c.GetProperty("loadout");
            var carrier=new Carrier(c.GetProperty("id").GetUInt64(),c.GetProperty("marketId").GetUInt64(),c.GetProperty("system").GetUInt64(),
                coords[0].GetDouble(),coords[1].GetDouble(),coords[2].GetDouble(),c.GetProperty("owner").GetInt32(),c.GetProperty("callsign").GetString()!,
                c.GetProperty("vanityName").GetString()!,c.GetProperty("state").GetString()!,c.GetProperty("arrival").GetInt64(),c.GetProperty("version").GetInt64(),
                c.GetProperty("instance").GetInt32(),Doubles(c.GetProperty("position")),Doubles(c.GetProperty("rotation")),c.GetProperty("fuel").GetInt32(),
                c.GetProperty("balance").GetInt64(),c.GetProperty("theme").GetString()!,c.GetProperty("docking").GetString()!,c.GetProperty("jumps").GetInt32(),
                LoadoutSlots.Select(slot=>loadout.GetProperty(slot).GetInt32()).ToArray(),
                c.GetProperty("crew").EnumerateArray().Select(n=>n.GetString()!).ToArray(),
                c.GetProperty("crewIds").EnumerateArray().Select(n=>n.GetInt64()).ToArray(),
                c.GetProperty("crewFemale").EnumerateArray().Select(n=>n.GetBoolean()).ToArray());
            if(carrier.Id==0||carrier.System is 0 or >SystemMask||carrier.Owner<0||carrier.Owner>=owners.Length||carrier.Position.Length!=3||carrier.Rotation.Length!=3
                ||carrier.Crew.Length!=CrewRoles.Length||carrier.CrewIds.Length!=3||carrier.CrewFemale.Length!=3
                ||carrier.Loadout.Select((option,slot)=>option<0||option>=catalogue[slot].Length).Any(bad=>bad)
                ||carrier.Callsign.Length is 0 or >16||carrier.VanityName.Length is 0 or >64||!byId.TryAdd(carrier.Id,carrier))
                throw new InvalidDataException("Invalid or duplicate synthetic carrier.");
            if(!bySystem.TryGetValue(carrier.System,out var list))bySystem[carrier.System]=list=[];
            if(list.Count>=MaximumCarriersPerSystem)throw new InvalidDataException("Too many synthetic carriers in one system.");
            list.Add(carrier);
        }
        return new()
        {
            Catalogue=catalogue,Squadrons=squadrons,Owners=owners,ById=byId,
            BySystem=bySystem.ToDictionary(pair=>pair.Key,pair=>pair.Value.ToArray()),
            Systems=bySystem.OrderBy(pair=>pair.Key).Select(pair=>(pair.Key,pair.Value[0].X,pair.Value[0].Y,pair.Value[0].Z)).ToArray()
        };
        static double[] Doubles(JsonElement array)=>array.EnumerateArray().Select(n=>n.GetDouble()).ToArray();
    }

    private static CarrierSet LoadCarriers(string root,IReadOnlyDictionary<string,string> files)=>ParseCarriers(Verified(root,files,"carriers.json.gz",MaximumCarriers));

    // ---- rendering (key order as captured) ------------------------------------------------------------------------------

    internal static string Render(Action<Utf8JsonWriter> write)
    {
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string RenderClaimed(ReadOnlySpan<ClaimedRow> rows,long now)
    {
        var copy=rows.ToArray();
        return Render(writer=>
        {
            writer.WriteStartArray();
            foreach(var row in copy)
            {
                var updated=now-row.Age;var beacon=updated+row.BeaconDelay;
                writer.WriteStartObject();
                writer.WriteNumber("commander_id",row.Commander);writer.WriteString("architect_name",row.Architect);
                writer.WriteNumber("starsystem_address",row.System);writer.WriteString("status",row.Initial?"STATUS_INITIAL":"STATUS_DEPLOYED");
                writer.WriteNumber("status_updated",updated);writer.WriteString("beacon_body_site_ua",row.BeaconSite);
                writer.WriteNumber("initial_station_body_address",row.BodyAddress);
                writer.WriteNumber("initial_station_construction_timeout",row.Initial?updated+InitialConstruction:beacon+ConstructionAfterBeacon);
                writer.WriteNumber("beacon_drop_timeout",beacon);
                if(row.MegashipMarket is {} market&&!row.Initial)
                {
                    writer.WriteNumber("colonisation_megaship_market_id",market);writer.WriteNumber("colonisation_megaship_arrival",updated+MegashipDelay);
                }
                else{writer.WriteNull("colonisation_megaship_market_id");writer.WriteNull("colonisation_megaship_arrival");}
                writer.WriteNumber("has_unused_construction_slots",row.Unused);writer.WriteNumber("has_inprogress_construction_slots",row.InProgress);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        });
    }

    internal static string RenderGalaxyMap(CarrierSet? carriers,double x,double y,double z,double radius,IReadOnlyList<(ulong System,double X,double Y,double Z)>? extra=null)
    {
        extra??=[];
        if(carriers is null&&extra.Count==0||radius<0)return "{\"systems\":[]}";
        var r2=Math.Min(radius,MaximumRadius);r2*=r2;
        return Render(writer=>
        {
            writer.WriteStartObject();writer.WriteStartArray("systems");
            var listed=new HashSet<ulong>();
            foreach(var s in carriers?.Systems??[])
            {
                double dx=s.X-x,dy=s.Y-y,dz=s.Z-z;
                if(dx*dx+dy*dy+dz*dz<=r2){writer.WriteNumberValue(s.System);listed.Add(s.System);}
            }
            // The owned carrier and the NPC shuttle carriers, each system once.
            foreach(var own in extra)
            {
                double dx=own.X-x,dy=own.Y-y,dz=own.Z-z;
                if(dx*dx+dy*dy+dz*dz<=r2&&listed.Add(own.System))writer.WriteNumberValue(own.System);
            }
            writer.WriteEndArray();writer.WriteEndObject();
        });
    }

    /// <summary>
    /// Everything one served carrier record carries, resolved (owner, squadron, loadout modules): a synthetic carrier (<see cref="View"/>) or the
    /// commander's own (<see cref="NativeCarrierVendor.OwnedView"/>). Names are plain text here and hex-encoded on the wire. BodyAddress: the body the
    /// position is relative to (system address | index &lt;&lt; 55); 0 = body 0 (the system address), as every synthetic carrier.
    /// </summary>
    internal sealed record CarrierView(ulong Id,ulong MarketId,ulong System,ulong UserId,ulong CommanderId,string OwnerName,ulong SquadronId,string SquadronName,
        string SquadronTag,string Callsign,string VanityName,string State,long Arrival,long Version,int Instance,double[] Position,double[] Rotation,int Fuel,
        long Balance,string Theme,string Docking,int Jumps,(string Name,long Id)?[] Modules,string[] Crew,long[] CrewIds,bool[] CrewFemale,int FreeSpace=25000,ulong BodyAddress=0,
        OwnerDetails? Owner=null,Departure? Next=null,bool Squadron=false);

    /// <summary>One crewRoster.roster member as served (IsFemale null for an inactive role).</summary>
    internal sealed record RosterEntry(string Role,uint Id,string Name,int Faction,bool? IsFemale,long Salary,bool Enabled,bool Active);
    /// <summary>
    /// A scheduled jump's destination as location.current.departure (pose relative to BodyAddress; Timestamp = departure time). State: the
    /// in-world state at the time of the reply (<see cref="NativeCarrierManagement.DepartureState"/>), served by fleetcarrier/system only.
    /// </summary>
    internal sealed record Departure(ulong System,ulong BodyAddress,int Instance,double[] Position,double[] Rotation,long Timestamp,string SystemKey,string State="confirmed");
    /// <summary>
    /// The owner-only members of the commander's own carrier (NativeCarrierManagement.Details); null for every synthetic carrier, whose replies stay
    /// byte-identical (pinned by SyntheticCarrierRepliesAreByteStable).
    /// </summary>
    internal sealed record OwnerDetails(IReadOnlyList<RosterEntry> Roster,long Balance,long Reserved,(string Service,int Rate)[] Taxes,int NumServices,
        int NumOptionalServices,long ServicesCost,long Maintenance,int CrewSpace,bool AllowNotorious,bool AllowIllegal,Departure? Departure,long? MovementCooldown,
        int BartenderOrders=0,long BartenderAllocated=0,int MicroresourceReserved=0,int MicroresourceUsed=0,int WarehouseCargo=0,
        NativeCarrierFinance? Trading=null);

    internal static CarrierView View(CarrierSet carriers,Carrier carrier)
    {
        var owner=carriers.Owners[carrier.Owner];
        var squadron=owner.Squadron>=0?carriers.Squadrons[owner.Squadron]:null;
        return new(carrier.Id,carrier.MarketId,carrier.System,owner.UserId,owner.CommanderId,owner.Name,squadron?.Id??0,squadron?.Name??"",squadron?.Tag??"",
            carrier.Callsign,carrier.VanityName,carrier.State,carrier.Arrival,carrier.Version,carrier.Instance,carrier.Position,carrier.Rotation,carrier.Fuel,
            carrier.Balance,carrier.Theme,carrier.Docking,carrier.Jumps,carrier.Loadout.Select((option,slot)=>carriers.Catalogue[slot][option]).ToArray(),
            carrier.Crew,carrier.CrewIds,carrier.CrewFemale);
    }

    /// <summary>The loadout slots in served order.</summary>
    internal static IReadOnlyList<string> Slots=>LoadoutSlots;
    /// <summary>The carrier crew roles in served order.</summary>
    internal static IReadOnlyList<string> Roles=>CrewRoles;

    internal static string RenderSystem(IReadOnlyList<CarrierView> list,string systemKey)=>Render(writer=>
    {
        writer.WriteStartObject();writer.WriteStartObject("carriers");
        foreach(var carrier in list)
        {
            writer.WriteStartObject(carrier.Id.ToString(CultureInfo.InvariantCulture));writer.WriteStartObject("fleetcarrier");
            WriteOwner(writer,carrier,info:false);
            writer.WriteBoolean("squadron",carrier.Squadron);writer.WriteNumber("body_site_id",carrier.Id);writer.WriteNumber("market_id",carrier.MarketId);
            WriteLocation(writer,carrier,systemKey,inWorld:true);
            writer.WriteNumber("version",carrier.Version);
            WriteLoadout(writer,carrier);WriteName(writer,carrier);
            writer.WriteString("state",carrier.State);
            writer.WriteEndObject();writer.WriteEndObject(); // the carrier entry and its wrapper
        }
        writer.WriteEndObject();writer.WriteEndObject(); // the list, then the document
    });

    internal static string RenderInfo(CarrierView carrier,string systemKey)=>Render(writer=>
    {
        writer.WriteStartObject();writer.WriteStartObject("fleetCarrier");
        WriteInfoMembers(writer,carrier,systemKey);
        writer.WriteEndObject();writer.WriteEndObject(); // fleetCarrier, then the document
    });

    /// <summary>The members of fleetcarrier/info's carrier object (captured order), without the enclosing object.</summary>
    internal static void WriteInfoMembers(Utf8JsonWriter writer,CarrierView carrier,string systemKey)
    {
        writer.WriteNumber("body_site_id",carrier.Id);writer.WriteNumber("market_id",carrier.MarketId);
        WriteOwner(writer,carrier,info:true);
        var owner=carrier.Owner;
        writer.WriteBoolean("squadron",carrier.Squadron);writer.WriteNumber("version",carrier.Version);writer.WriteBoolean("illegalConsumables",owner?.AllowIllegal??false);
        writer.WriteNumber("fuel",carrier.Fuel);writer.WriteString("theme",carrier.Theme);
        writer.WriteStartObject("stats");
        foreach(var name in new[]{"allTimeDockedCmdrs","numCmdrsAffectingNotoriety","numOwnStoredShips","numOwnStoredModules","numOwnStoredData",
            "numShipsUsingBlackMarket","numCmdrsWithStoredShips","numCmdrsWithStoredModules","numCmdrsWithStoredData"})writer.WriteNumber(name,0);
        writer.WriteStartObject("crewTotals");
        writer.WriteStartObject("captain");writer.WriteNumber("totalDistance",carrier.Jumps*203.7);writer.WriteNumber("totalJumps",carrier.Jumps);writer.WriteEndObject();
        foreach(var name in new[]{"commodities","refuel","repair","rearm"}){writer.WriteStartObject(name);writer.WriteEndObject();}
        writer.WriteStartObject("shipyard");writer.WriteNumber("transfers",0);writer.WriteEndObject();
        foreach(var name in new[]{"outfitting","blackmarket","voucherredemption","socialspace","bartender","pioneersupplies","vistagenomics"}){writer.WriteStartObject(name);writer.WriteEndObject();}
        writer.WriteStartObject("carrierfuel");writer.WriteNumber("deposited",carrier.Jumps*90);writer.WriteEndObject();
        writer.WriteEndObject();writer.WriteEndObject(); // the two objects that hold the service blocks
        writer.WriteStartObject("reputation");foreach(var key in new[]{"2","3","4","5"})writer.WriteNumber(key,100);writer.WriteEndObject();
        writer.WriteString("state",carrier.State);
        writer.WriteStartObject("decommission");writer.WriteNumber("value",0);writer.WriteBoolean("timestamp",false);writer.WriteNumber("nextTimestamp",0);writer.WriteEndObject();
        writer.WriteStartObject("finance");
        if(owner is null)
        {
            writer.WriteNumber("bankBalance",carrier.State=="debtState"?-carrier.Balance/20:carrier.Balance);writer.WriteNumber("bankReservedBalance",0);writer.WriteNumber("taxation",0);
            writer.WriteStartObject("service_taxation");
            foreach(var name in new[]{"bartender","pioneersupplies","rearm","refuel","repair","shipyard","outfitting"})writer.WriteNumber(name,0);
            writer.WriteEndObject();
            writer.WriteNumber("numServices",4);writer.WriteNumber("numOptionalServices",0);writer.WriteNumber("debtThreshold",-300_000_000);
            writer.WriteNumber("maintenance",5_000_000);writer.WriteNumber("maintenanceToDate",5_000_000);writer.WriteNumber("coreCost",5_000_000);
            writer.WriteNumber("servicesCost",0);writer.WriteNumber("servicesCostToDate",0);writer.WriteNumber("jumpsCost",0);writer.WriteNumber("numJumps",0);
        }
        else
        {
            // Captured key order; the "to date" values (part of the week, official) are served as the full week (LOCAL POLICY: no weekly clock yet).
            writer.WriteNumber("bankBalance",owner.Balance);writer.WriteNumber("bankReservedBalance",owner.Reserved);writer.WriteNumber("taxation",0);
            writer.WriteStartObject("service_taxation");foreach(var (name,rate) in owner.Taxes)writer.WriteNumber(name,rate);writer.WriteEndObject();
            writer.WriteNumber("numServices",owner.NumServices);writer.WriteNumber("numOptionalServices",owner.NumOptionalServices);writer.WriteNumber("debtThreshold",-300_000_000);
            writer.WriteNumber("maintenance",owner.Maintenance);writer.WriteNumber("maintenanceToDate",owner.Maintenance);writer.WriteNumber("coreCost",owner.Maintenance-owner.ServicesCost);
            writer.WriteNumber("servicesCost",owner.ServicesCost);writer.WriteNumber("servicesCostToDate",owner.ServicesCost);writer.WriteNumber("jumpsCost",0);writer.WriteNumber("numJumps",0);
        }
        foreach(var (name,first,second,third) in new[]{("market","cargoTotalValue","numCommodsForSale","numCommodsPurchaseOrders"),
            ("blackMarket","cargoTotalValue","numCommodsForSale","numCommodsPurchaseOrders"),
            ("bartender","microresourcesTotalValue","microresourcesForSale","microresourcesPurchaseOrders")})
        {
            // Only the concourse bar has owner purchase orders. NPC demand and private deliveries are not orders here.
            var bar=name=="bartender"&&owner is not null;
            var card=name switch{"market"=>owner?.Trading?.Market,"blackMarket"=>owner?.Trading?.Warehouse,_=>owner?.Trading?.Bar};
            writer.WriteStartObject(name);writer.WriteNumber(first,card?.StockValue??0);writer.WriteNumber("allTimeProfit",card?.AllTimeProfit??0);
            writer.WriteNumber(second,card?.TypesForSale??0);writer.WriteNumber(third,bar?owner!.BartenderOrders:0);
            writer.WriteNumber("balanceAllocForPurchaseOrders",bar?owner!.BartenderAllocated:0);
            writer.WriteStartArray("profitHistory");
            for(var i=0;i<NativeCarrierFinance.Weeks;i++)writer.WriteNumberValue(card?.History[i]??0);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteStartObject("crewRoster");writer.WriteStartObject("roster");
        foreach(var entry in owner?.Roster??[])
        {
            writer.WriteStartObject(entry.Role);
            writer.WriteNumber("id",entry.Id);writer.WriteString("name",entry.Name);writer.WriteNumber("faction",entry.Faction);
            if(entry.IsFemale is {} female)writer.WriteBoolean("isFemale",female);else writer.WriteNull("isFemale");
            writer.WriteNumber("salary",entry.Salary);writer.WriteBoolean("enabled",entry.Enabled);writer.WriteBoolean("active",entry.Active);
            writer.WriteEndObject();
        }
        for(var role=0;owner is null&&role<CrewRoles.Length;role++)
        {
            var active=role<3;
            writer.WriteStartObject(CrewRoles[role]);
            writer.WriteNumber("id",active?carrier.CrewIds[role]:0);writer.WriteString("name",carrier.Crew[role]);writer.WriteNumber("faction",0);
            if(active)writer.WriteBoolean("isFemale",carrier.CrewFemale[role]);else writer.WriteNull("isFemale");
            writer.WriteNumber("salary",CrewSalaries[role]);writer.WriteBoolean("enabled",active);writer.WriteBoolean("active",active);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();writer.WriteStartArray("cooldowns");writer.WriteEndArray();writer.WriteString("theme","defaultTheme");writer.WriteEndObject();
        writer.WriteStartObject("capacityUsage");
        // Only enabled exchange stock is offered. Do not count personal cargo twice or alter free space.
        int offered=owner?.Trading is {} trading?trading.Market.UnitsForSale+trading.Warehouse.UnitsForSale:0;
        foreach(var (name,amount) in new[]{("shipPacks",0),("modulePacks",0),("cargoForSale",offered),("cargoNotForSale",(owner?.WarehouseCargo??0)-offered),("cargoSpaceReserved",0),("crew",owner?.CrewSpace??0),
            ("freeSpace",carrier.FreeSpace),("microresourceCapacityTotal",1000),
            ("microresourceCapacityFree",1000-(owner?.MicroresourceReserved??0)-(owner?.MicroresourceUsed??0)),("microresourceCapacityUsed",owner?.MicroresourceUsed??0),
            ("microresourceCapacityReserved",owner?.MicroresourceReserved??0),("squadronBankTotal",0)})writer.WriteNumber(name,amount);
        writer.WriteEndObject();
        writer.WriteStartArray("inventory");writer.WriteEndArray();
        writer.WriteStartObject("resourceinventory");foreach(var name in new[]{"items","components","consumables","datas"}){writer.WriteStartArray(name);writer.WriteEndArray();}writer.WriteEndObject();
        writer.WriteStartArray("modulePacks");writer.WriteEndArray();writer.WriteStartArray("shipPacks");writer.WriteEndArray();
        if(owner?.MovementCooldown is {} cooldown)writer.WriteNumber("movementCooldown",cooldown);else writer.WriteBoolean("movementCooldown",false);
        writer.WriteStartObject("decomission");writer.WriteNumber("value",0);writer.WriteNumber("nextTimestamp",0);writer.WriteEndObject();
        writer.WriteNumber("carrierManagementEnabled",owner is null?0:1);writer.WriteNumber("starsystem_id",carrier.System);writer.WriteNumber("notoriety",0);
        WriteName(writer,carrier);
        writer.WriteStartObject("docking");writer.WriteString("accessLevel",carrier.Docking);writer.WriteBoolean("notoriousAccess",owner?.AllowNotorious??false);writer.WriteEndObject();
        WriteLoadout(writer,carrier);WriteLocation(writer,carrier,systemKey);
    }

    private static void WriteOwner(Utf8JsonWriter writer,CarrierView carrier,bool info)
    {
        // Owner, squadron and vanity names are hex-encoded UTF-8 on the wire (proven on 2067 captured carrier records);
        // the callsign is plain text. fleetcarrier/system and fleetcarrier/info order the owner members differently.
        writer.WriteStartObject("owner");
        writer.WriteNumber("user_id",carrier.UserId);writer.WriteNumber("cmdr_id",carrier.CommanderId);
        if(!info)writer.WriteString("name",Hex(carrier.OwnerName));
        writer.WriteNumber("squadron_id",carrier.SquadronId);writer.WriteString("squadron_name",Hex(carrier.SquadronName));
        writer.WriteString("squadron_tag",Hex(carrier.SquadronTag));
        if(info)writer.WriteString("name",Hex(carrier.OwnerName));
        writer.WriteNull("xboxXID");writer.WriteNull("ps4AcctId");
        writer.WriteEndObject();
    }

    /// <summary>
    /// "location":{"current":{systemAddress, body_site_id, instance_id, arrival{...}, departure}} (bodyAddr: the carrier's body, else body 0).
    /// <paramref name="inWorld"/>: the fleetcarrier/system record (time-staged departure state and location.planned); the owner view serves the
    /// same state except "processed", which stays "confirmed" there (NativeCarrierManagement.OwnerDepartureState).
    /// </summary>
    internal static void WriteLocation(Utf8JsonWriter writer,CarrierView carrier,string systemKey,bool inWorld=false)
    {
        // Synthetic carriers: body 0 (the main star; body address == system address) always exists; the pack has no body catalogue.
        // The owned carrier: its vendor station's body when known (NativeCarrierVendor.BodyPose).
        writer.WriteStartObject("location");writer.WriteStartObject("current");
        writer.WriteNumber("systemAddress",carrier.System);writer.WriteNumber("body_site_id",carrier.Id);writer.WriteNumber("instance_id",carrier.Instance);
        writer.WriteStartObject("arrival");
        writer.WriteNumber("instance_id",carrier.Instance);writer.WriteNumber("starsystem_id",carrier.System);writer.WriteNumber("systemAddress",carrier.System);
        writer.WriteNumber("bodyAddr",carrier.BodyAddress!=0?carrier.BodyAddress:carrier.System);
        writer.WriteNumber("posX",carrier.Position[0]);writer.WriteNumber("posY",carrier.Position[1]);writer.WriteNumber("posZ",carrier.Position[2]);
        writer.WriteNumber("rotX",carrier.Rotation[0]);writer.WriteNumber("rotY",carrier.Rotation[1]);writer.WriteNumber("rotZ",carrier.Rotation[2]);
        writer.WriteNumber("timestamp",carrier.Arrival);writer.WriteString("state","success");writer.WriteString("systemKey",systemKey);
        writer.WriteBoolean("suppressInActiveIsland",false);writer.WriteBoolean("alwaysVisible",false);
        writer.WriteEndObject();
        // Official fleetcarrier/system (13,719 carriers): current always carries departure, null for a parked carrier. The owned carrier's scheduled jump:
        // the destination record in the arrival's shape (EVIDENCE: the 20 captured departures carry the same 15 keys) and the departure time.
        // EVIDENCE (client 334925): the in-world record takes departure timestamp+state (346CBE0 maps pending 1, confirmed 3, processed 5); the
        // carrier leaves the old system only once that time has passed with state 5 (selector 34749C0), and the 5 s tick 2385920 polls
        // bodysite/state while the known state is behind the time bucket (34696C0). So fleetcarrier/system serves the time-staged state; the owner
        // view (info, owner replies) is time-staged too but never "processed" (NativeCarrierManagement.OwnerDepartureState; the savegame serves no
        // departure) (EDO-research/carrier-jump-visuals-334925.md).
        // A visitor carrier's departure (NPC shuttle carriers, Next): EVIDENCE official visitor fleetcarrier/system records carry current.departure
        // (13,719 captured carriers, the 20 departing ones with the same 15 keys); synthetic carriers never set it (byte-stable).
        var next=carrier.Owner?.Departure??carrier.Next;
        if(next is not null)WriteDeparture(writer,"departure",next,inWorld?next.State:NativeCarrierManagement.OwnerDepartureState(next.State));
        else writer.WriteNull("departure");
        writer.WriteEndObject();
        // EVIDENCE: every captured departing carrier also carries location.planned {systemAddress, body_site_id, instance_id, arrival} whose arrival
        // equals current.departure member for member. POLICY: served for census parity only (334925 has no "planned" string; the client ignores it).
        if(inWorld&&next is not null)
        {
            writer.WriteStartObject("planned");
            writer.WriteNumber("systemAddress",next.System);writer.WriteNumber("body_site_id",carrier.Id);writer.WriteNumber("instance_id",next.Instance);
            WriteDeparture(writer,"arrival",next,next.State);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    internal static void WriteDeparture(Utf8JsonWriter writer,string name,Departure next,string state)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("instance_id",next.Instance);writer.WriteNumber("starsystem_id",next.System);writer.WriteNumber("systemAddress",next.System);
        writer.WriteNumber("bodyAddr",next.BodyAddress);
        writer.WriteNumber("posX",next.Position[0]);writer.WriteNumber("posY",next.Position[1]);writer.WriteNumber("posZ",next.Position[2]);
        writer.WriteNumber("rotX",next.Rotation[0]);writer.WriteNumber("rotY",next.Rotation[1]);writer.WriteNumber("rotZ",next.Rotation[2]);
        writer.WriteNumber("timestamp",next.Timestamp);writer.WriteString("state",state);writer.WriteString("systemKey",next.SystemKey);
        writer.WriteBoolean("suppressInActiveIsland",false);writer.WriteBoolean("alwaysVisible",false);
        writer.WriteEndObject();
    }

    private static void WriteLoadout(Utf8JsonWriter writer,CarrierView carrier)
    {
        writer.WriteStartObject("loadout");writer.WriteString("carrier",Model(carrier));WriteModules(writer,carrier);writer.WriteEndObject();
    }

    /// <summary>
    /// GET fleetcarrier/loadout: {"CarrierDockB":{"Carrier":"CarrierDockB","modules":{...}}} (EVIDENCE: the official reply of capture
    /// full-20261029-213852; the client reads root "CarrierDockB" then "modules", 1458120). The modules are the info loadout's.
    /// </summary>
    internal static string RenderLoadout(CarrierView carrier)=>Render(writer=>
    {
        // The root stays the client's literal "CarrierDockB" (1458120 reads it, 0x51C12A0) for a squadron carrier too; "Carrier" names the model.
        writer.WriteStartObject();writer.WriteStartObject("CarrierDockB");writer.WriteString("Carrier",Model(carrier));WriteModules(writer,carrier);
        writer.WriteEndObject();writer.WriteEndObject(); // CarrierDockB, then the document
    });

    /// <summary>
    /// The carrier model of loadout.carrier: "CarrierDockB_Squadron" for a squadron carrier, else "CarrierDockB". EVIDENCE: every captured carrier
    /// record with squadron true (22 distinct carriers of the fleetcarrier/system and info captures) carries loadout.carrier CarrierDockB_Squadron,
    /// every one with squadron false CarrierDockB.
    /// </summary>
    private static string Model(CarrierView carrier)=>carrier.Squadron?NativeCarrierVendor.SquadronVariant:NativeCarrierVendor.PersonalVariant;

    /// <summary>The "modules" object of a carrier loadout: every slot in served order, {"module":{...}} or {} when empty (captured shape).</summary>
    private static void WriteModules(Utf8JsonWriter writer,CarrierView carrier)
    {
        writer.WriteStartObject("modules");
        for(var slot=0;slot<LoadoutSlots.Length;slot++)
        {
            writer.WriteStartObject(LoadoutSlots[slot]);
            if(carrier.Modules[slot] is var (name,id))
            {
                writer.WriteStartObject("module");
                writer.WriteNumber("id",id);writer.WriteString("name",name);writer.WriteNumber("value",0);writer.WriteNumber("unloaned",0);
                writer.WriteBoolean("free",false);writer.WriteNumber("health",1_000_000);writer.WriteBoolean("on",true);writer.WriteNumber("priority",0);
                writer.WriteNumber("excess",0);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteName(Utf8JsonWriter writer,CarrierView carrier)
    {
        writer.WriteStartObject("name");
        writer.WriteString("callsign",carrier.Callsign);writer.WriteString("vanityName",Hex(carrier.VanityName));writer.WriteString("filteredVanityName",Hex(carrier.VanityName));
        writer.WriteEndObject();
    }

    internal static string Hex(string text)=>Convert.ToHexStringLower(Encoding.UTF8.GetBytes(text));
}
