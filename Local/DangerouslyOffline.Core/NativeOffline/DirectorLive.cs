using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Galaxy map's live section (docs/v2/event-director/GALAXY.md "Live systems"): systems that are new or changed in this world since the static atlas was
/// built, sent next to the catalogue so the launcher shows them without an atlas rebuild. Two sources, both read-only on the detached snapshot:
/// <list type="bullet">
/// <item>The caller's own colonisation claims (<see cref="AccountState.NativeColonisation"/>; never another account's): the only mechanism that creates new
/// systems. Failed claims and records that fail <see cref="NativeColonyClaim.Valid"/> are skipped.</item>
/// <item>NPC changes from the BGS map (<see cref="DatabaseState.Bgs"/>, at most 1024 simulated systems) and the retained conquests
/// (<see cref="DatabaseState.BgsOwnership"/>): an expansion faction that arrived, or that took control. NPCs never create systems or stations here
/// (BgsModel.Arrive only adds a faction to an existing faction home), so these rows only flag catalogue systems.</item>
/// </list>
/// Addresses are decimal strings. Coordinates: the economy pack, then the pilot's reported StarPos, else the id64 boxel centre with its error in ly (est).
/// The section is capped at <see cref="LiveByteCap"/> bytes (the client's director reply bound is 16 MB and the catalogue can take 10.7 MB in base64);
/// colonies first, then takeovers, then arrivals, newest first. Never throws: a failure is logged and the map is served without it.
/// </summary>
internal static partial class DirectorConsole
{
    internal const int LiveFormat=1,LiveByteCap=1024*1024,LiveFacilityCap=32,LiveArrivedCap=8;
    internal const string Colony="colony",Npc="npc";
    internal const string Claimed="claimed",Building="building",Complete="complete",Established="established",Arrived="arrived",Takeover="takeover",
        Captured="captured";

    // A colony outside the economy pack takes its name and StarPos from the pilot's reported discoveries; a star does not move, so a hit is kept an
    // hour and a miss (not visited yet) five minutes. At most 256 entries (16 claims per account), cleared when full.
    private const int ReportedCacheCap=256;
    private const long ReportedHitMs=60*60*1000,ReportedMissMs=5*60*1000;
    private static readonly Dictionary<(string Workspace,string Setting,ulong Address),(string? Name,(double X,double Y,double Z)? Coords,long Until)> ReportedCache=[];

    private static JsonObject? Live(DatabaseState state,AccountState account,string pack,string workspace,long now)
    {
        try
        {
            var rows=new List<JsonObject>();
            rows.AddRange(LiveColonies(account,pack,workspace));
            var seen=rows.Select(row=>Field(row,"system")).ToHashSet(StringComparer.Ordinal);
            rows.AddRange(LiveNpc(state).Where(row=>seen.Add(Field(row,"system"))));
            var result=new JsonArray();long bytes=0;var kept=0;
            foreach(var row in rows)
            {
                var size=System.Text.Encoding.UTF8.GetByteCount(row.ToJsonString())+1;
                if(bytes+size>LiveByteCap)break;
                bytes+=size;kept++;result.Add(row);
            }
            if(kept<rows.Count)OfflineDiagnostics.Current?.Write("info","director","live.truncated","The galaxy map's live section reached its size cap.",
                new Dictionary<string,string?>{["kept"]=Id((ulong)kept),["dropped"]=Id((ulong)(rows.Count-kept))});
            return new JsonObject{["format"]=LiveFormat,["now"]=now,["truncated"]=rows.Count-kept,["rows"]=result};
        }
        catch(Exception error)when(error is not (OutOfMemoryException or StackOverflowException))
        {
            OfflineDiagnostics.Current?.Write("warning","director","live.failed","The galaxy map's live systems could not be read; the map is served without them.",exception:error);
            return null;
        }
    }

    /// <summary>The caller's valid, not failed claims as live rows, oldest claim first (at most <see cref="NativeColonisationLedger.MaximumClaims"/>);
    /// <paramref name="only"/> (detail) reads that system's claim alone.</summary>
    internal static IReadOnlyList<JsonObject> LiveColonies(AccountState account,string pack,string workspace,ulong only=0)
    {
        var claims=account.NativeColonisation.Claims.Where(claim=>claim?.Valid()==true&&!claim.IsFailed&&(only==0||claim.SystemAddress==only)).GroupBy(claim=>claim!.SystemAddress)
            .Select(group=>group.Last()!).OrderBy(claim=>claim.ClaimedUnix).ThenBy(claim=>claim.SystemAddress).ToList();
        if(claims.Count==0)return [];
        var markets=new NativeMarketServices(pack);
        Galaxy.GalaxyStore? store=null;var opened=false;
        var setting=Environment.GetEnvironmentVariable(Galaxy.GalaxyStore.Variable)??"";
        (string? Name,(double X,double Y,double Z)? Coords) Reported(ulong address)
        {
            // Opening the store re-reads the discovery files, so answers are kept per workspace and address (see ReportedCache).
            var key=(workspace,setting,address);var now=Environment.TickCount64;
            lock(ReportedCache)
                if(ReportedCache.TryGetValue(key,out var cached)&&cached.Until>now)return (cached.Name,cached.Coords);
            (string? Name,(double X,double Y,double Z)? Coords) found;
            try
            {
                if(!opened){opened=true;store=Galaxy.GalaxyStore.FromEnvironment(workspace);}
                found=store?.ReportedSystem(address)??(null,null);
            }
            // A store that cannot be opened or read is a miss too: kept five minutes, so a map refresh does not retry it every time.
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException){found=(null,null);}
            lock(ReportedCache)
            {
                if(ReportedCache.Count>=ReportedCacheCap)ReportedCache.Clear();
                ReportedCache[key]=(found.Name,found.Coords,now+(found.Coords is null?ReportedMissMs:ReportedHitMs));
            }
            return found;
        }
        var rows=new List<JsonObject>();
        foreach(var claim in claims)
        {
            SystemEconomy? known=null;
            try{known=markets.SystemInfo(claim.SystemAddress);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException){}
            var reported=known?.Coords is null||known.Name is not {Length:>0}?Reported(claim.SystemAddress):(null,null);
            var station=claim.Established?claim.Station:null;
            var name=station?.SystemName is {Length:>0} published?published:known?.Name is {Length:>0} packed?packed:reported.Name??"";
            var stage=claim.State switch
            {
                NativeColonyClaim.Claimed=>Claimed,
                NativeColonyClaim.Deployed=>Building,
                _=>claim.Established?Established:Complete,
            };
            var row=Row(claim.SystemAddress,name,Colony,stage,known?.Coords??reported.Coords,
                station?.EstablishedUnix??claim.CompletedUnix??claim.DeployedUnix??claim.ClaimedUnix);
            row["tier"]=ColonySystemLevels.Tier(claim.Recipe)+1;
            if(stage!=Established&&claim.Depot is {} depot)
                row["depot"]=new JsonObject{["name"]=depot.Name,["provided"]=depot.Provided.Values.Sum(),["required"]=depot.Required.Values.Sum()};
            if(station is not null)
                row["port"]=new JsonObject{["name"]=station.Name,["faction"]=station.Faction,["economy"]=station.Economy,["population"]=station.Population,
                    ["operational"]=station.OperationalUnix??station.EstablishedUnix};
            var facilities=new JsonArray();
            foreach(var facility in claim.Facilities.Where(facility=>facility is not null).Take(LiveFacilityCap))
                facilities.Add(new JsonObject{["name"]=facility.Name,["planetary"]=facility.Planetary,["built"]=facility.IsBuilt});
            if(facilities.Count>0)row["facilities"]=facilities;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>NPC changes: expansion arrivals and takeovers of the simulated systems, then the retained conquests of evicted ones. Takeovers first,
    /// then the newest change. A damaged entry is skipped.</summary>
    internal static IReadOnlyList<JsonObject> LiveNpc(DatabaseState state)
    {
        var found=new List<(bool Takeover,long Since,ulong Address,JsonObject Row)>();
        var warm=new HashSet<ulong>();
        foreach(var (key,value) in state.Bgs??[])
        {
            if(!ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address is 0 or >FactionIdentity.SystemMask)continue;
            warm.Add(address);
            try
            {
                if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("fa",out var factions)||factions.ValueKind!=JsonValueKind.Array)continue;
                var arrived=new List<string>();
                foreach(var faction in factions.EnumerateArray())
                    if(faction.ValueKind==JsonValueKind.Object&&Flag(faction,"x")&&!Flag(faction,"g")&&Text(faction,"n") is {Length:>0 and <=256} name)arrived.Add(name);
                var captures=0;
                if(value.TryGetProperty("se",out var sites)&&sites.ValueKind==JsonValueKind.Array)
                    foreach(var site in sites.EnumerateArray())
                        if(site.ValueKind==JsonValueKind.Object&&site.TryGetProperty("n",out var n)&&n.TryGetInt32(out var count)&&count>0)captures+=count;
                if(arrived.Count==0&&captures==0)continue;
                var controller=Text(value,"c") is {Length:<=256} c?c:"";
                var takeover=controller.Length>0&&arrived.Contains(controller,StringComparer.Ordinal);
                var since=value.TryGetProperty("s",out var stamp)&&stamp.TryGetInt64(out var s)&&s>0?s:0;
                // Settlement ownership changes without a newcomer faction are their own stage, not an arrival.
                var row=Row(address,"",Npc,takeover?Takeover:arrived.Count>0?Arrived:Captured,null,since);
                row["controller"]=controller;
                row["arrived"]=new JsonArray(arrived.Take(LiveArrivedCap).Select(name=>(JsonNode)JsonValue.Create(name)!).ToArray());
                if(captures>0)row["captures"]=captures;
                found.Add((takeover,since,address,row));
            }
            catch(Exception error)when(error is InvalidOperationException or FormatException){}
        }
        foreach(var (key,value) in state.BgsOwnership??[])
        {
            if(!ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address is 0 or >FactionIdentity.SystemMask||warm.Contains(address))continue;
            try
            {
                if(value.Deserialize(OwnerProjectionJson.Default.OwnerProjection) is not {} owner||owner.Address!=address||owner.Members is not {Length:>0})continue;
                var controller=owner.Controller is {Length:>0 and <=256} c?c:"";
                var row=Row(address,"",Npc,Takeover,null,Math.Max(0,owner.Stamp));
                row["controller"]=controller;
                row["arrived"]=new JsonArray(owner.Members.Where(m=>m?.Name is {Length:>0 and <=256}).Take(LiveArrivedCap).Select(m=>(JsonNode)JsonValue.Create(m.Name)!).ToArray());
                found.Add((true,owner.Stamp,address,row));
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or NotSupportedException){}
        }
        return found.OrderByDescending(f=>f.Takeover).ThenByDescending(f=>f.Since).ThenBy(f=>f.Address).Select(f=>f.Row).ToList();
    }

    private static JsonObject Row(ulong address,string name,string kind,string stage,(double X,double Y,double Z)? coords,long since)
    {
        double[] at;double est;
        if(coords is {} real&&double.IsFinite(real.X)&&double.IsFinite(real.Y)&&double.IsFinite(real.Z)){at=[real.X,real.Y,real.Z];est=0;}
        else{var (x,y,z,uncertainty,_)=NpcCarrierRouteBuilder.BoxelCentre(address);at=[x,y,z];est=Math.Round(uncertainty,2);}
        return new JsonObject{["system"]=Id(address),["name"]=name,["kind"]=kind,["stage"]=stage,
            ["xyz"]=new JsonArray(at.Select(v=>(JsonNode)JsonValue.Create(Math.Round(v,5))).ToArray()),["est"]=est,["since"]=since};
    }
    private static bool Flag(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.True;
    private static string? Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
}
