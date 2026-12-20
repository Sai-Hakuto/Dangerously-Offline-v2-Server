using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Powerplay 2 rank rewards ("care packages") collected at the Power Contact (POWERPLAY-PACK.md, "Rank rewards (care packages)").
/// <para>EVIDENCE (client 334925, static, read-only Ghidra projects):</para>
/// <list type="bullet">
/// <item>GET powerplay2/commander/package/list is parsed by 2573F20: <c>packages[]</c>, each row <c>slot</c> (int, the package key),
/// <c>miniCarePackage</c> (bool), <c>date</c> and <c>expiry</c> (int64), <c>items{credits, mats{"&lt;id&gt;":{qty, conversionRate}},
/// onFootMats{...}}</c>. The member names of <c>mats</c> and <c>onFootMats</c> are read with a decimal string-to-uint (52DB20): they are the
/// material ids. A slot not in the previous list raises the "care package earned" notification (258F640); a slot still listed after its claim
/// raises "$Notification_Powerplay_CarePackage_NotFullyClaimed;" (1F66DC0).</item>
/// <item>The reward screen (1F75EE0) writes the credits line only when <c>credits</c> is nonzero; the expiry line (1E9ADA0) takes
/// <c>expiry</c> in unix seconds (one day = 0x15180) and writes no time for 0.</item>
/// <item>The claim is request type 0xE of the microresource manager (2537930: "2.0/elite/powerplay2/commander/package/claim", the same request
/// kind as the captured PUT commander/microresources/collect). Its builder (340EB30) appends <c>&amp;slot=&lt;slot&gt;</c> to the commander query
/// and sends no body. The success reply goes through 2550D60, which reads only <c>microresources</c> (the ship-material inventory document of
/// the collect reply), <c>locker</c> and <c>fleetcarrier</c>: no credits member.</item>
/// </list>
/// <para>No official package was ever captured (every official package/list was <c>{packages:[]}</c>; the captured pledged commander stayed at
/// rank 0), so the contents are LOCAL POLICY (see <see cref="Contents"/>).</para>
/// <para>POLICY: one package per rank reached above rank 1 (rank 1 costs 0 merits and comes with the pledge), slot = the rank, so ranks reached
/// before this server listed packages are still claimable (retroactive). Claimed ranks are kept on the ledger (<see cref="NativePowerplayLedger.ClaimedPackages"/>);
/// a claimed slot leaves the list. The rank is the served <c>rankPower</c> (NativePowerplayRanks), so packages exist only for a commander pledged to a
/// power of the active Powerplay pack.</para>
/// <para>POLICY (credits): no credits. The claim reply has no credits member the client reads, and whether the client adds a package's credits to
/// its own balance is not traced. A server-only credit would leave the client's balance behind the server's, and every later purchase that
/// reports finalCredits would be refused (NativeStationModel.SettleClientDebit). Ship materials travel in the reply the client applies.</para>
/// </summary>
internal static class NativePowerplayCarePackages
{
    internal const string ListPath="/2.0/elite/powerplay2/commander/package/list",ClaimPath="/2.0/elite/powerplay2/commander/package/claim";
    /// <summary>POLICY: the first rank with a package (rank 1 is the pledge itself).</summary>
    internal const int FirstRank=2;
    /// <summary>POLICY: the most unclaimed packages listed at once, lowest ranks first (the rank can reach 9999).</summary>
    internal const int MaximumListed=20;
    /// <summary>POLICY: a full care package every this many ranks; every other rank gives a mini package.</summary>
    internal const int FullPackageEvery=10;
    /// <summary>POLICY: units of each material of a mini package, and of a full package.</summary>
    internal const int MiniQuantity=3,FullQuantity=5;
    /// <summary>4.5 policy: one private-store ARX per unit that does not fit. Match the displayed conversion rate.</summary>
    internal const int ConversionRate=1;
    /// <summary>POLICY: a listed package expires this many turns after the current turn starts (rolled weekly, so nothing expires offline).</summary>
    internal const int ExpiryTurns=4;
    private static readonly string[] Categories=["Raw","Manufactured","Encoded"];

    /// <summary>The ship-material grade of a catalogue row by its capacity (G1 300 ... G5 100, the client's per-grade caps).</summary>
    internal static int Grade(NativeMaterialStack row)=>row.Capacity switch{300=>1,250=>2,200=>3,150=>4,100=>5,_=>0};

    /// <summary>
    /// The contents of the package of <paramref name="rank"/> (LOCAL POLICY, deterministic per power and rank): one material of each category
    /// (Raw, Manufactured, Encoded); a mini package gives <see cref="MiniQuantity"/> units at grade 1 + (rank - 2) mod 5 (grades cycle with the
    /// rank), a full package (every <see cref="FullPackageEvery"/>th rank) <see cref="FullQuantity"/> units of two grade-5 materials of each
    /// category. A category without that grade (Raw stops at grade 4) takes its highest lower grade. Ids from <paramref name="catalogue"/>, by id.
    /// </summary>
    internal static IReadOnlyList<(uint Id,int Quantity)> Contents(uint power,int rank,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        var full=rank%FullPackageEvery==0;
        var grade=full?5:1+(rank-FirstRank)%5;
        var result=new List<(uint,int)>();
        for(var category=0;category<Categories.Length;category++)
        {
            // POLICY (owner 2026-11-22): the Thargoid materials are endgame mission rewards; a care package keeps the contents it had before they were served.
            var rows=catalogue.Where(row=>row.Type==Categories[category]&&Grade(row) is >0&&!NativeMissionRewards.IsThargoidMaterial(row.Name)).ToArray();
            var available=rows.Select(Grade).Where(value=>value<=grade).DefaultIfEmpty(0).Max();
            var pool=rows.Where(row=>Grade(row)==available).OrderBy(row=>row.Id).ToArray();
            if(pool.Length==0)continue;
            var start=(int)(((long)power+(long)rank*7+category)%pool.Length);
            for(var pick=0;pick<(full?2:1)&&pick<pool.Length;pick++)
                result.Add((pool[(start+pick)%pool.Length].Id,full?FullQuantity:MiniQuantity));
        }
        return result;
    }

    /// <summary>Unclaimed ranks with a package: FirstRank..the served rank, without the claimed ones, lowest first, at most MaximumListed.</summary>
    internal static IReadOnlyList<int> Unclaimed(AccountState account,int rank)
    {
        if(rank<FirstRank)return [];
        var claimed=account.NativePowerplay.ClaimedPackages.ToHashSet();
        var result=new List<int>();
        for(var value=FirstRank;value<=rank&&result.Count<MaximumListed;value++)if(!claimed.Contains(value))result.Add(value);
        return result;
    }

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,long now,
        Func<uint,bool> served,NativePowerplayRanks.Table? table,IReadOnlyList<NativeMaterialStack>? catalogue=null,NativeChatCommands? notifications=null)
    {
        if(path is not(ListPath or ClaimPath))return null;
        NativeProfileData.OwnCommander(account,query);
        catalogue??=BundledData.NativeMaterials;
        var rank=NativePowerplayRanks.Served(account,served,table);
        if(path==ListPath)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
            return NativeDataReply.Json(List(account,rank,now,catalogue));
        }
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
        var slot=(int)NativeStationModel.Long(query,"slot",0,int.MaxValue);
        return Claim(account,rank,slot,catalogue,now,notifications);
    }

    private static IReadOnlyList<(uint Id,int Quantity)> Remaining(NativePowerplayLedger ledger,int slot,IReadOnlyList<NativeMaterialStack> catalogue)
        =>ledger.PendingPackages?.TryGetValue(slot,out var rest)==true
            ?rest.Select(pair=>(pair.Key,pair.Value)).ToArray():Contents(ledger.PowerId,slot,catalogue);

    internal static JsonObject List(AccountState account,int rank,long now,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        var packages=new JsonArray();
        var turn=NativePowerplayAssignments.TurnStart(now);
        foreach(var value in Unclaimed(account,rank))
        {
            var mats=new JsonObject();
            foreach(var (id,quantity) in Remaining(account.NativePowerplay,value,catalogue))
                mats[id.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["qty"]=quantity,["conversionRate"]=ConversionRate};
            packages.Add(new JsonObject
            {
                ["slot"]=value,["miniCarePackage"]=value%FullPackageEvery!=0,["date"]=turn,
                ["expiry"]=turn+ExpiryTurns*NativePowerplayAssignments.TurnSeconds,
                ["items"]=new JsonObject{["credits"]=0,["mats"]=mats,["onFootMats"]=new JsonObject()},
            });
        }
        return new JsonObject{["packages"]=packages};
    }

    /// <summary>
    /// Fill available capacity, convert stack overflow to ARX on 4.5, then retain any unpayable remainder.
    /// A claim of an already claimed slot (a retried request whose reply was
    /// lost) changes nothing and answers the current inventory. A slot without a package (unpledged, below FirstRank or above the rank) is refused.
    /// </summary>
    private static NativeDataReply Claim(AccountState account,int rank,int slot,IReadOnlyList<NativeMaterialStack> catalogue,long now,NativeChatCommands? notifications)
    {
        // Soft (§0 D1): the microresource manager disconnected on a failed reply before; a slot without a package answers the unchanged inventory.
        if(slot<FirstRank||slot>rank)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.package.refused","A Powerplay care package claim named no package; nothing changed.",
                new Dictionary<string,string?>{["slot"]=slot.ToString(CultureInfo.InvariantCulture),["rank"]=rank.ToString(CultureInfo.InvariantCulture)});
            return Reply(account,catalogue);
        }
        var ledger=account.NativePowerplay;
        if(ledger.ClaimedPackages.Contains(slot))
        {
            OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.package.replayed","A claimed Powerplay care package was claimed again; nothing changed.",
                new Dictionary<string,string?>{["slot"]=slot.ToString(CultureInfo.InvariantCulture)});
            return Reply(account,catalogue);
        }
        NativeCombatServices.RequireAlive(account);
        var save=NativeStationModel.Current(account);
        var rows=NativeMicroresourceServices.Rows(save.Materials,catalogue);
        var granted=0;var pending=new Dictionary<uint,int>();
        int arx=0;
        int room=NativeContentBuild.LawAndDisorder(account)?NativeArxLedger.MaximumBalance-account.NativeArx.TotalBalance:0;
        foreach(var (id,quantity) in Remaining(ledger,slot,catalogue))
        {
            var index=rows.FindIndex(row=>row.Id==id);
            if(index<0){pending[id]=quantity;continue;}
            var row=rows[index];
            var taken=Math.Clamp(row.Capacity-row.Quantity,0,quantity);
            var converted=Math.Min(quantity-taken,(room-arx)/ConversionRate);
            arx+=converted*ConversionRate;
            if(taken+converted<quantity)pending[id]=quantity-taken-converted;
            granted+=taken;
            rows[index]=row with{Quantity=row.Quantity+taken};
        }
        // The client expects the same slot back when the package could not be fully claimed.
        if(granted>0||arx>0)
        {
            if(granted>0)NativeStationModel.Commit(account,save with{Materials=rows});
            else account.Commander.Revision=checked(account.Commander.Revision+1);
            account.NativeArx.TotalBalance+=arx;
            if(pending.Count!=0)(ledger.PendingPackages??=[])[slot]=pending;
            else
            {
                ledger.PendingPackages?.Remove(slot);
                if(ledger.PendingPackages?.Count==0)ledger.PendingPackages=null;
                ledger.ClaimedPackages.Add(slot);
                ledger.ClaimedPackages.Sort();
            }
            if(NativeContentBuild.LawAndDisorder(account))
                notifications?.PackageReceipt(account,now,rank,slot,granted,arx,pending.Values.Sum());
        }
        OfflineDiagnostics.Current?.Write("info","business.powerplay",pending.Count==0?"powerplay.package.claimed":"powerplay.package.pending","Powerplay care package claim processed.",
            new Dictionary<string,string?>{["slot"]=slot.ToString(CultureInfo.InvariantCulture),["granted"]=granted.ToString(CultureInfo.InvariantCulture),
                ["arx"]=arx.ToString(CultureInfo.InvariantCulture),["pending"]=pending.Values.Sum().ToString(CultureInfo.InvariantCulture)});
        return Reply(account,catalogue);
    }

    private static NativeDataReply Reply(AccountState account,IReadOnlyList<NativeMaterialStack> catalogue)=>
        NativeDataReply.Json(new JsonObject{["microresources"]=NativeMaterials.Document(NativeMicroresourceServices.Rows(NativeStationModel.Current(account).Materials,catalogue))});
}
