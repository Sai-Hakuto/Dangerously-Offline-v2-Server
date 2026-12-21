using System.Text.Json.Nodes;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Economy.DirectorV2;

namespace DangerouslyOffline.Core;

internal static partial class DirectorConsole
{
    private static string Id(ulong n)=>n.ToString(CultureInfo.InvariantCulture);
    private static string Field(JsonObject o,string name)=>o[name] is JsonValue v&&v.TryGetValue<string>(out var text)?text:"";
    private static ulong Address(JsonObject o,string name)=>ulong.TryParse(Field(o,name),NumberStyles.None,CultureInfo.InvariantCulture,out var n)?n:0;
    private static long Number(JsonObject o,string name)=>o[name] is JsonValue v&&long.TryParse(v.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var n)?n:0;

    private static string Version(AccountState account)=>WorldEventLog.Id("scenario",account.Id,account.Commander.Revision,
        string.Join(",",account.DirectorScenarios?.Select(s=>$"{s.Id}/{s.End}")??[]),
        string.Join(",",account.NativeCommunityGoals.Generated.Select(g=>$"{g.Id}/{g.StartUnix}")));

    internal static JsonObject Execute(DatabaseState state,AccountState account,JsonObject request,string workspace)
    {
        if(!NativeContentBuild.LawAndDisorder(account))throw new InvalidDataException("A 4.5 pilot is required.");
        var root=Path.Combine(workspace,"native-resources");
        var pack=Environment.GetEnvironmentVariable(NativeMarketServices.PackVariable);
        if(string.IsNullOrWhiteSpace(pack))pack=Path.Combine(root,"economy-20261029c-test");
        var action=Field(request,"action");
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(action=="map")return Map(state,account,root,pack,now,workspace);
        if(action is not ("start" or "stop" or "detail"))throw new InvalidDataException("Unknown director operation.");
        if(action!="detail"&&Field(request,"version")!=Version(account))throw new InvalidOperationException("The pilot changed. Refresh the map.");
        var address=Address(request,"system");
        if(address is 0 or >FactionIdentity.SystemMask)throw new InvalidDataException("Invalid system.");
        return Command(state,account,request,address,pack,now,workspace);
    }

    private static JsonObject Header(AccountState account,long now)
    {
        var events=new JsonArray();
        foreach(var s in account.DirectorScenarios??[])
            if(s.Start<=now&&s.End>now)events.Add(new JsonObject{["id"]=s.Id,["kind"]=s.Kind,["system"]=Id(s.System),["name"]=s.Name,
                ["a"]=s.A,["b"]=s.B,["end"]=s.End});
        foreach(var goal in account.NativeCommunityGoals.Generated.Where(g=>g.Action is {SettledUnix:0}&&g.StartUnix<=now&&g.ExpiryUnix>now))
            events.Add(new JsonObject{["id"]=Id(goal.Id),["kind"]="goal",["system"]=Id(goal.SystemAddress),["name"]=goal.SystemName,
                ["a"]=goal.MarketName,["b"]=goal.Action!.Commodity,["end"]=goal.ExpiryUnix,["target"]=goal.Action.Target,
                ["accepted"]=account.NativeCommunityGoals.Entries.FirstOrDefault(e=>e.Id==goal.Id)?.Contribution??0});
        return new(){["ok"]=true,["current"]=Id(account.NativeSave!.Profile.CurrentSystem),["version"]=Version(account),["events"]=events,["now"]=now};
    }

    private static JsonObject Map(DatabaseState state,AccountState account,string root,string pack,long now,string workspace)
    {
        var result=Header(account,now);
        var path=Path.Combine(root,"director-galaxy.json.gz");
        var replay=Path.Combine(root,"director-campaign.json.gz");
        if(File.Exists(path))
        {
            var bytes=Read(path,8*1024*1024);
            using var stream=new GZipStream(new MemoryStream(bytes),CompressionMode.Decompress);
            using var doc=JsonDocument.Parse(stream);
            var fingerprint=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(pack,"manifest.json"))));
            if(doc.RootElement.GetProperty("manifest").GetString()!=fingerprint)
                throw new InvalidDataException("Rebuild the atlas for this economy pack.");
            result["catalogue"]=Convert.ToBase64String(bytes);
            if(File.Exists(replay))result["campaign"]=Convert.ToBase64String(Read(replay,2*1024*1024));
        }
        else result["catalogue"]=DigestFallback(pack);
        var profiles=new JsonObject();
        foreach(var leader in DirectorRegistry.Bundled.Leaders)
        {
            var p=PowerPersona.For(leader.Name);
            profiles[leader.Name]=new JsonObject{["ru"]=p.Ru,["en"]=p.En,["attack"]=p.Attack,["disruption"]=p.Disruption,
                ["relief"]=p.Relief,["diplomacy"]=p.Diplomacy,["research"]=p.Research};
        }
        result["personas"]=profiles;
        result["surveys"]=MapSurveys(root,workspace,account.NativeSave!.Profile.CurrentSystem);
        if(Environment.GetEnvironmentVariable(NativeThargoidWorld.Variable)?.Trim()=="1")
            result["fronts"]=MapFronts(NativeThargoidWar.FromEnvironment(),NativeThargoidEscalation.MapSnapshot(workspace,now));
        // Colonies and NPC changes since the atlas (DirectorLive.cs); a launcher that predates it ignores the member.
        if(Live(state,account,pack,workspace,now) is {} live)result["live"]=live;
        return result;
    }
    private static byte[] Read(string path,long max)=>new FileInfo(path).Length<=max?File.ReadAllBytes(path):
        throw new InvalidDataException("Director archive is too large.");

    // Older installs have coordinates, population and allegiance even without a named atlas.
    private static string DigestFallback(string root)
    {
        var pack=EconomyPack.Open(root);
        var digest=DailyDigestPack.Load(root,pack.DailyDigestSha256??throw new InvalidDataException("The economy digest is missing."));
        using var memory=new MemoryStream();
        using(var zip=new GZipStream(memory,CompressionLevel.Fastest,true))
        using(var writer=new Utf8JsonWriter(zip))
        {
            writer.WriteStartObject();writer.WriteNumber("format",1);writer.WriteBoolean("digest",true);
            writer.WriteStartArray("leaders");writer.WriteEndArray();
            writer.WriteStartArray("rows");
            for(int page=0;page<digest.Pages;page++)foreach(var row in digest.ReadPage(page))
            {
                writer.WriteStartArray();writer.WriteStringValue(Id(row.Address));writer.WriteStringValue("");
                writer.WriteNumberValue(row.X);writer.WriteNumberValue(row.Y);writer.WriteNumberValue(row.Z);
                writer.WriteNumberValue(-1);writer.WriteNumberValue(row.Population);writer.WriteNumberValue(0);
                writer.WriteStringValue(row.Allegiance);writer.WriteStringValue(row.Security);writer.WriteEndArray();
            }
            writer.WriteEndArray();writer.WriteEndObject();
        }
        return Convert.ToBase64String(memory.ToArray());
    }

    private static JsonObject Command(DatabaseState state,AccountState account,JsonObject request,ulong address,string pack,long now,string workspace)
    {
        var operation=Field(request,"action");
        var current=(account.DirectorScenarios??[]).Where(s=>s.Start<=now&&s.End>now).ToList();
        var prior=current.SingleOrDefault(s=>s.System==address);
        if(operation=="stop")
        {
            if(prior==null||prior.Id!=Field(request,"id"))throw new InvalidOperationException("Scenario already ended.");
            current.Remove(prior);
            current.Add(prior with{End=now});
            account.DirectorScenarios=current;
            return Header(account,now);
        }
        var markets=new NativeMarketServices(pack);
        var stars=new NativeStarsystemCatalog(pack,workspace,account.Id);
        SystemEconomy? Resolve(ulong id)
        {
            var value=markets.SystemInfo(id);
            if(value!=null&&state.Bgs?.TryGetValue(Id(id),out var saved)==true)
                value=BgsModel.Apply(value,BgsModel.Deserialize(Encoding.UTF8.GetBytes(saved.GetRawText()),id));
            return value;
        }
        // The pilot's own colony (DirectorLive.cs) rides along in detail; a new colony system outside the economy pack gets a locked reply, not an error.
        var own=operation=="detail"?LiveColonies(account,pack,workspace,address).FirstOrDefault():null;
        var resolved=Resolve(address);
        if(resolved is null&&own is not null)
        {
            var value=Header(account,now);
            value["name"]=Field(own,"name");value["system"]=Id(address);value["economy"]=own["port"]?["economy"]?.GetValue<string>()??"";
            value["controller"]=own["port"]?["faction"]?.GetValue<string>()??"";
            value["locked"]=true;value["conflict"]=false;value["front"]=false;value["goals"]=false;
            value["factions"]=new JsonArray();value["stations"]=new JsonArray();value["live"]=own;
            return value;
        }
        var system=resolved??throw new InvalidDataException("System absent from the economy pack.");
        var locked=account.NativeSave?.SystemMetadata?.Address==address||stars.IsAuthored(address)
            ||stars.Pinned.Unavailable||stars.Pinned.Current?.Find(address)!=null;
        var visible=prior==null?system:ManualWorld.Apply(system,prior);
        var factions=visible.Factions.Select(f=>f.Name).Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct().ToArray();
        var liveWar=system.BgsConflicts.Any(c=>c.Status is BgsModel.Pending or BgsModel.Active)
            ||system.Factions.Any(f=>f.ActiveStates.Append(f.State).Select(MarketModel.NormalizeState)
                .Any(s=>s is BgsModel.War or BgsModel.CivilWar or BgsModel.Election));
        var ax=NativeThargoidWar.FromEnvironment().Listed(address,system.Name)!=null
            ||NativeThargoidEscalation.MapSnapshot(workspace,now).Find(address)!=null;
        var populated=system.Population>0&&factions.Length>0&&system.Markets.Any(m=>!m.IsFleetCarrier);
        var table=locked||!populated?null:stars.Factions(address);
        var service=new NativeCommunityGoalServices(null,()=>now,Resolve,stars.Factions){OrdersEnabled=_=>true};
        bool Open(SystemEconomy here,EconomyMarket m)=>!stars.DarkStation(m.MarketId)&&!m.IsFleetCarrier
            &&(m.Pads.Small>0||m.Pads.Medium>0||m.Pads.Large>0)
            &&!m.HasService("Engineer");
        if(operation=="detail")
        {
            var value=Header(account,now);
            value["name"]=system.Name;value["system"]=Id(address);value["economy"]=system.PrimaryEconomy;
            value["controller"]=system.ControllingFaction?.Name??"";
            value["locked"]=locked||!populated||table==null;value["conflict"]=liveWar;value["front"]=ax;
            value["factions"]=new JsonArray(visible.Factions.Select(f=>(JsonNode)new JsonObject{
                ["name"]=f.Name,["state"]=f.State,["allegiance"]=f.Allegiance,["share"]=f.Influence}).ToArray());
            var stations=new JsonArray();
            foreach(var m in visible.Markets.Where(m=>!m.IsFleetCarrier).OrderBy(m=>m.Distance))
            {
                var offers=new JsonArray();
                if(table?.FirstOrDefault(f=>f.Name==m.ControllingFaction) is {} actor&&Open(visible,m))
                {
                    var site=new CommunityGoalSite(address,system.Name,m,actor,actor.Government,actor.Allegiance);
                    foreach(var id in DirectorGoalFactory.Candidates(DirectorGoalKind.Procurement,site))
                        offers.Add(new JsonObject{["id"]=id,["ru"]=DirectorGoalFactory.GoodsName(id,true),["en"]=DirectorGoalFactory.GoodsName(id,false)});
                }
                stations.Add(new JsonObject{["id"]=Id(m.MarketId),["name"]=m.Name,["type"]=m.Type,["owner"]=m.ControllingFaction,["offers"]=offers});
            }
            value["stations"]=stations;
            value["goals"]=service.CanIssue(account,now);
            if(own is not null)value["live"]=own;
            return value;
        }
        if(locked||!populated||table==null)throw new InvalidDataException("This system cannot host scenarios.");
        var kind=Field(request,"kind");
        long hours=Number(request,"hours");
        if(hours is not (6 or 24 or 72))throw new InvalidDataException("Unsupported duration.");
        var a=Field(request,"a");var b=Field(request,"b");
        var eventId=Guid.NewGuid().ToString("N");
        if(kind=="goal")
        {
            var target=Address(request,"market");
            var commodity=Number(request,"commodity");
            if(commodity is <=0 or >uint.MaxValue||!service.CanIssue(account,now)||visible.Market(target) is not {} port
                ||!Open(visible,port)||markets.Reference is not {} reference)throw new InvalidDataException("Order unavailable.");
            IEnumerable<SystemEconomy> Nearby()
            {
                if(visible.Coords is not {} point||markets.OpenPack() is not {} data||data.DailyDigestSha256==null)yield break;
                foreach(var next in NativeMissionNeighbourIndex.FromPack(data).Near(point,address,NativeCommunityGoalServices.SiteRadiusLy,8))
                    if(stars.Pinned.Current?.Find(next.System)==null&&Resolve(next.System) is {} other)yield return other;
            }
            IReadOnlyList<MarketCommodity> Quotes(SystemEconomy area,EconomyMarket m)
            {
                var delta=NativeMarketServices.LoadDelta(state,m.MarketId);
                return delta.Invalid?[]:markets.ListedRows(area,m,delta.State,now*1000,reference);
            }
            var need=new DirectorNeed(DirectorGoalKind.Procurement,"commander.contract",eventId,port.ControllingFaction,
                Market:target,Until:now+hours*3600,Goods:new HashSet<uint>{(uint)commodity});
            if(service.Commission(account,visible,[need],Nearby(),Open,Quotes,now,WorldEventLog.Sink(state))!=1)
                throw new InvalidDataException("No available supply, legal route or funding for this order.");
            return Header(account,now);
        }
        if(prior!=null||current.Count>=16||ax||kind is not ("war" or "invasion" or "disaster"))
            throw new InvalidDataException("Scenario unavailable.");
        if(kind!="invasion"&&(!factions.Contains(a)||table.All(f=>f.Name!=a||f.Hidden)))
            throw new InvalidDataException("Select a local faction.");
        if(kind=="war"&&(liveWar||a==b||!factions.Contains(b)||table.All(f=>f.Name!=b||f.Hidden)))
            throw new InvalidDataException("Select two different available factions.");
        current.Add(new(kind,address,system.Name,kind=="invasion"?"":a,kind=="war"?b:"",now,now+hours*3600,eventId));
        account.DirectorScenarios=current;
        return Header(account,now);
    }
}
