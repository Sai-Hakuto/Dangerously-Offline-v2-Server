using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>The situation of a board's station in the Thargoid war (docs/TW-WAR-BOARDS-SPEC.md section 3).</summary>
internal enum NativeTwBoardSituation
{
    /// <summary>No war list, or a station neither in nor near a listed system: the board is unchanged.</summary>
    Normal,
    /// <summary>Outside every listed system, within the war file's neighbourRadiusLy of a listed Alert or Invasion system.</summary>
    Neighbour,
    /// <summary>A station of a listed system that is not attacked (Alert with a Normal station, Recovery).</summary>
    War,
    /// <summary>A station whose state is UnderAttack or Burning, or any station of an Invasion or Controlled system.</summary>
    Attacked,
}

/// <summary>What a family is for on a war-zone board (docs/TW-WAR-BOARDS-SPEC.md section 3.1, POLICY).</summary>
internal enum NativeTwBoardRole
{
    /// <summary>A Thargoid-war family (<see cref="NativeThargoidWarFamilies.Member"/>).</summary>
    War,
    /// <summary>Civic help the war needs: donations of credits or goods, supplies to the station, aid goods to a crisis, rescues, evacuations,
    /// settlement defence (<see cref="NativeTwBoards.SupportKeys"/>).</summary>
    Support,
    /// <summary>Every other family: kept on an attacked board within its share.</summary>
    Other,
    /// <summary>Makes no sense at an attacked station (pirate massacres, infiltration, sightseeing and tourism, an unknown family): removed there.
    /// On a War or Neighbour board only the pirate massacres and infiltration are thinned (one in four kept).</summary>
    Removed,
}

/// <summary>The board surface an offer lists on: the mission board, the passenger lounge or the concourse terminal. Each keeps its own count.</summary>
internal enum NativeTwBoardSurface{Ship,Lounge,OnFoot}

/// <summary>
/// War-zone board shaping (docs/TW-WAR-BOARDS-SPEC.md section 3). The war changes the MIX of a board, never its size (owner maintainer 2026-11-18: «Мы же решили
/// что меняем соотношение миссий - почему тогда их стало реально меньше?»; «там по идее миссии по доставке медикаментов еды и прочего и кредитов могли
/// оставить даже в таргоид системе»). Runs once on a generated board, after every pass and the event offers. A Normal board is never touched.
/// <para>POLICY, per surface (<see cref="NativeTwBoardSurface"/>):</para>
/// <list type="bullet">
/// <item>Attacked: the families that make no sense there go (<see cref="NativeTwBoardRole.Removed"/>). The surface's target is its count of non-war offers
/// before the shaping (what the board holds without the war). War offers fill <see cref="WarShare"/> of it, support <see cref="SupportShare"/>, the other
/// allowed families the rest; a share a role cannot fill passes to the next (war, support, other). Every war offer stays, so a surface whose war offers
/// alone exceed the target keeps them all.</item>
/// <item>War or Neighbour: one in <see cref="ReducedKeepOneIn"/> pirate massacre and infiltration offer stays (<see cref="Reduced"/>); the freed slots are
/// filled with war and support offers in the ratio of their shares, then other allowed ones. The surface keeps its count.</item>
/// </list>
/// <para>Which existing offers stay is decided from the war list and each offer's own hash (no draw). New offers come from the <see cref="Backfill"/> the board
/// supplies, which draws after every other offer of the board, so no earlier offer moves. Never above the board's count before the shaping (the ledger's bound).</para>
/// </summary>
internal static class NativeTwBoards
{
    /// <summary>POLICY: of the reduced offers, a War or Neighbour board keeps those whose hash is a multiple of this (one in four).</summary>
    internal const uint ReducedKeepOneIn=4;
    /// <summary>POLICY (owner 2026-11-18, coordinator's weights): the share of an attacked surface's target given to the war families.</summary>
    internal const double WarShare=0.50;
    /// <summary>POLICY: the share of an attacked surface's target given to the support families; the other allowed families get the rest (0.15).</summary>
    internal const double SupportShare=0.35;
    /// <summary>
    /// POLICY (docs/TW-WAR-BOARDS-SPEC.md 3.1): civic help that stays at an attacked station. Credit donations (AltruismCredits and its state names), goods
    /// donations (Altruism and its state names), supplies brought to the station (Collect, its wing, crisis and fleet names), aid goods for a crisis destination
    /// (DeliveryCrisis: only goods the state needs, such as medicines or food), rescues (Rescue, RescueCrisis, RescuePlanet), civilian evacuations from the
    /// lounge (PassengerEvacuation, EvacuationNames, the wounded and medical evacuations, PassengerGroupsLeaving) and the settlement defence on foot.
    /// </summary>
    internal static readonly IReadOnlySet<string> SupportKeys=new HashSet<string>(StringComparer.Ordinal)
    {
        "AltruismCredits","AltruismCreditsState","Altruism","AltruismState",
        "Collect","CollectWing","CollectCrisis","CollectFleet","DeliveryCrisis",
        "Rescue","RescueCrisis","RescuePlanet",
        "PassengerEvacuation","EvacuationNames",NativeWoundedEvacuationFamily.FamilyKey,NativeMedicalEvacuationFamily.FamilyKey,NativeWoundedRefugeeFallbackFamily.FamilyKey,"PassengerGroupsLeaving",
        "OnFootDefence","OnFootDefenceCanister",
    };
    /// <summary>POLICY: sightseeing and tourism, removed at an attacked station (nobody tours a station under attack).</summary>
    internal static readonly IReadOnlySet<string> TourismKeys=new HashSet<string>(StringComparer.Ordinal){"Sightseeing","SightseeingConflict","SightseeingRoles","LongDistanceExpedition"};
    /// <summary>POLICY: rounds of fresh offers one family may be asked for while a board is backfilled (each round asks every giver once).</summary>
    internal const int BackfillRounds=4;
    /// <summary>POLICY: offers one family may add to a board by the backfill (the inferred pass bound).</summary>
    internal const int BackfillPerFamily=8;
    private static int noFamiliesLogged;

    /// <summary>
    /// Adds up to <paramref name="count"/> new offers of <paramref name="role"/> families that list on <paramref name="surface"/> and returns how many it added
    /// (fewer when the families offer nothing more). Supplied by the board (<see cref="NativeMissionServices"/>); the only step of the shaping that draws.
    /// </summary>
    internal delegate int Backfill(NativeTwBoardSurface surface,NativeTwBoardRole role,int count);

    /// <summary>
    /// The situation of the board at <paramref name="market"/> in <paramref name="system"/>. <paramref name="coordinates"/>: the pack coordinates of a
    /// populated system from the neighbour index (no pack shard is read; null when unknown); <paramref name="destinations"/>: the board's destination
    /// pool, which places a system the war file names only by name. No draw.
    /// </summary>
    internal static NativeTwBoardSituation Situation(NativeThargoidWar? war,ulong system,string systemName,ulong market,string marketName,
        Func<ulong,(double X,double Y,double Z)?> coordinates,IReadOnlyList<NativeMissionDestination> destinations)
    {
        if(war is not {Configured:true})return NativeTwBoardSituation.Normal;
        if(war.StationState(system,systemName,market,marketName,system) is {} state)
            return state.Phase is NativeThargoidWarPhase.Invasion or NativeThargoidWarPhase.Controlled
                ||state.Station is NativeThargoidStationState.UnderAttack or NativeThargoidStationState.Burning?NativeTwBoardSituation.Attacked:NativeTwBoardSituation.War;
        return Near(war,system,coordinates,destinations)?NativeTwBoardSituation.Neighbour:NativeTwBoardSituation.Normal;
    }
    /// <summary>Whether a listed Alert or Invasion system lies within the neighbour radius of <paramref name="system"/> (the board is outside every listed system).</summary>
    internal static bool Near(NativeThargoidWar war,ulong system,Func<ulong,(double X,double Y,double Z)?> coordinates,IReadOnlyList<NativeMissionDestination> destinations)
    {
        var here=coordinates(system);
        foreach(var listed in war.Systems)
        {
            if(listed.Phase is not (NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion))continue;
            if(listed.Address!=0&&here is {} a&&coordinates(listed.Address) is {} b)
            {
                if(Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z))<=war.NeighbourRadiusLy)return true;
                continue;
            }
            // Named only, or a system the index does not know: the board's destination pool (at most 8 systems within 50 ly) places it.
            if(destinations.Any(value=>value.DistanceLy<=war.NeighbourRadiusLy&&(listed.Address!=0?(value.System&FactionIdentity.SystemMask)==(listed.Address&FactionIdentity.SystemMask)
                :value.SystemName.Equals(listed.Name,StringComparison.OrdinalIgnoreCase))))return true;
        }
        return false;
    }
    /// <summary>The pirate massacres (space, skimmer, wing/state variants, on foot) and the on-foot Infiltration tab; never a Thargoid-war family, never the
    /// faction-war massacre (a war between two factions is not a pirate hunt).</summary>
    internal static bool Reduced(NativeMissionFamily family)=>!NativeThargoidWarFamilies.Member(family)
        &&(family is NativeMassacreFamily or NativeOnFootMassacreFamily||NativeOnFootBoardTabs.Of(family)==NativeOnFootBoardTabs.Tab.Infiltration);
    /// <summary>The family's role on a war-zone board (<see cref="NativeTwBoardRole"/>); an unknown family (null) is <see cref="NativeTwBoardRole.Removed"/>.</summary>
    internal static NativeTwBoardRole Role(NativeMissionFamily? family)=>family switch
    {
        null=>NativeTwBoardRole.Removed,
        _ when NativeThargoidWarFamilies.Member(family)=>NativeTwBoardRole.War,
        _ when Reduced(family)||TourismKeys.Contains(family.Key)=>NativeTwBoardRole.Removed,
        _ when SupportKeys.Contains(family.Key)=>NativeTwBoardRole.Support,
        _=>NativeTwBoardRole.Other,
    };
    /// <summary>The surface a family lists on (the lounge and the concourse terminal by the family's own flags; else the mission board).</summary>
    internal static NativeTwBoardSurface SurfaceOf(NativeMissionFamily family)=>family.OnFootBoard?NativeTwBoardSurface.OnFoot:family.PassengerBoard?NativeTwBoardSurface.Lounge:NativeTwBoardSurface.Ship;

    /// <summary>Offers the shaping never removes: the AX interceptor test presets (EDO_MISSION_TESTMODE ax-*, a Thargoid hunt on the base massacre).</summary>
    internal static bool Exempt(NativeMissionOffer offer)=>NativeMissionTestMode.IsInterceptorOffer(offer);
    /// <summary>Whether a reserved offer (the two-step illegal evacuation's second leg) may be placed on this board: on an attacked board (<see cref="NativeMissionBoard.WarOnly"/>)
    /// not a family removed there (independent review: reserved offers are placed after the shaping and would bypass it). A refused offer stays reserved.</summary>
    internal static bool ReservedAllowed(NativeMissionBoard board,NativeMissionFamily family)=>!board.WarOnly||Role(family)!=NativeTwBoardRole.Removed;

    /// <summary>
    /// Applies the situation to a generated board (see the class summary); marks an attacked board (<see cref="NativeMissionBoard.WarOnly"/>). Returns how many
    /// offers were removed. <paramref name="backfill"/>: the board's source of new offers (null: nothing is added, as in a unit test of the removal alone).
    /// </summary>
    internal static int Shape(NativeMissionBoard board,NativeTwBoardSituation situation,NativeMissionGate gate,Backfill? backfill=null)
    {
        if(situation==NativeTwBoardSituation.Normal||board.Offers.Count==0)return 0;
        // Opted out of every TW family (the rollback W7): the war list changes no board, attacked or near (independent review).
        if(!NativeMissionFamilies.Enabled(gate).Any(NativeThargoidWarFamilies.Member))
        {
            if(Interlocked.Exchange(ref noFamiliesLogged,1)==0)
                OfflineDiagnostics.Current?.Write("info","missions","tw.board.no-war-families","A war-zone board keeps its ordinary offers: no Thargoid-war family is opted in.");
            return 0;
        }
        backfill??=(_,_,_)=>0;
        var bound=board.Offers.Count;
        var before=Counts(board);
        int removed;var added=0;
        if(situation==NativeTwBoardSituation.Attacked)
        {
            // No war offer on this board (a Controlled station without a named state has no TW giver, or no destination fits): the board stays as it was,
            // so a station the war has not reached with a single mission keeps its ordinary board.
            if(!board.Offers.Any(offer=>Role(NativeMissionFamilies.Find(offer.Family))==NativeTwBoardRole.War))
            {
                OfflineDiagnostics.Current?.Write("info","missions","tw.board.no-war-offer","An attacked station's board has no Thargoid-war offer; its ordinary offers stay.");
                return 0;
            }
            var targets=Enum.GetValues<NativeTwBoardSurface>().ToDictionary(surface=>surface,surface=>board.Offers.Count(offer=>Surface(offer)==surface&&Role(NativeMissionFamilies.Find(offer.Family))!=NativeTwBoardRole.War));
            removed=board.Offers.RemoveAll(offer=>!Exempt(offer)&&Role(NativeMissionFamilies.Find(offer.Family))==NativeTwBoardRole.Removed);
            foreach(var surface in Enum.GetValues<NativeTwBoardSurface>())
            {
                var (cut,put)=Rebalance(board,surface,targets[surface],backfill);
                removed+=cut;added+=put;
            }
            board.WarOnly=true;
        }
        else
        {
            removed=board.Offers.RemoveAll(offer=>!Exempt(offer)&&NativeMissionFamilies.Find(offer.Family) is {} family&&Reduced(family)&&offer.Hash%ReducedKeepOneIn!=0);
            foreach(var surface in Enum.GetValues<NativeTwBoardSurface>())
            {
                var free=Math.Min(before[surface]-Count(board,surface),bound-board.Offers.Count);
                if(free<=0)continue;
                var war=backfill(surface,NativeTwBoardRole.War,(int)Math.Round(free*WarShare/(WarShare+SupportShare),MidpointRounding.AwayFromZero));
                added+=war+Spill(board,surface,before[surface],bound,backfill,NativeTwBoardRole.Support,NativeTwBoardRole.War,NativeTwBoardRole.Other);
            }
        }
        // Never above the count before the shaping (the ledger's board bound, NativeMissionLedger.Validate): true by construction; a breach drops the last
        // added offers (the backfill appends) and logs.
        if(board.Offers.Count>bound)
        {
            var excess=board.Offers.Count-bound;
            board.Offers.RemoveRange(bound,excess);added-=excess;
            OfflineDiagnostics.Current?.Write("warning","missions","tw.board.bound","A war-zone board went above its count before the shaping; the last added offers were dropped.",
                new Dictionary<string,string?>{["dropped"]=excess.ToString(CultureInfo.InvariantCulture)});
        }
        if(removed>0||added>0)
        {
            var after=Counts(board);
            var fields=new Dictionary<string,string?>{["situation"]=situation.ToString(),["removed"]=removed.ToString(CultureInfo.InvariantCulture),
                ["added"]=added.ToString(CultureInfo.InvariantCulture),["kept"]=board.Offers.Count.ToString(CultureInfo.InvariantCulture)};
            foreach(var surface in Enum.GetValues<NativeTwBoardSurface>())
                fields[surface.ToString().ToLowerInvariant()]=before[surface].ToString(CultureInfo.InvariantCulture)+"->"+after[surface].ToString(CultureInfo.InvariantCulture);
            OfflineDiagnostics.Current?.Write("info","missions","tw.board.shaped","A war-zone board was shaped (docs/TW-WAR-BOARDS-SPEC.md section 3).",fields);
        }
        return removed;
    }
    /// <summary>
    /// One surface of an attacked board (the removed families already gone): war offers up to their share (backfilled), then support up to its share (existing
    /// first, lowest hash first, then backfilled), then the other allowed offers up to their share; then whatever slots are left: more existing support and
    /// other offers, then more war, support and other offers backfilled. Support and other offers beyond the target go. Returns (removed, added).
    /// </summary>
    private static (int Removed,int Added) Rebalance(NativeMissionBoard board,NativeTwBoardSurface surface,int target,Backfill backfill)
    {
        var roles=new Dictionary<NativeMissionOffer,NativeTwBoardRole?>(ReferenceEqualityComparer.Instance);
        // The offer's role when it lists on this surface, else null.
        NativeTwBoardRole? On(NativeMissionOffer offer)
        {
            if(!roles.TryGetValue(offer,out var role))
                roles[offer]=role=NativeMissionFamilies.Find(offer.Family) is {} family&&SurfaceOf(family)==surface?Role(family):null;
            return role;
        }
        // War offers and the exempt test presets always stay; the selection below decides which support and other offers stay.
        var kept=new HashSet<NativeMissionOffer>(ReferenceEqualityComparer.Instance);
        var holding=board.Offers.Count(offer=>On(offer) is {} role&&(role==NativeTwBoardRole.War||Exempt(offer)));
        // The surface ends at max(target, its war offers): its target plus its war offers before the shaping is its count before the shaping, so the board never
        // ends above its count before the shaping (the ledger bound; Shape checks it once more).
        int Room()=>target-holding;
        var warQuota=(int)Math.Round(target*WarShare,MidpointRounding.AwayFromZero);
        var supportQuota=(int)Math.Round(target*SupportShare,MidpointRounding.AwayFromZero);
        var otherQuota=Math.Max(0,target-warQuota-supportQuota);
        var added=0;
        var war=board.Offers.Count(offer=>On(offer)==NativeTwBoardRole.War);
        if(war<warQuota)added+=Add(NativeTwBoardRole.War,Math.Min(warQuota-war,Room()));
        var support=Keep(NativeTwBoardRole.Support,supportQuota);
        if(support<supportQuota)added+=Add(NativeTwBoardRole.Support,Math.Min(supportQuota-support,Room()));
        Keep(NativeTwBoardRole.Other,otherQuota);
        // Slots a role could not fill: the existing offers first (no draw), then fresh ones.
        Keep(NativeTwBoardRole.Support,int.MaxValue);Keep(NativeTwBoardRole.Other,int.MaxValue);
        foreach(var role in new[]{NativeTwBoardRole.War,NativeTwBoardRole.Support,NativeTwBoardRole.Other})added+=Add(role,Room());
        var removed=board.Offers.RemoveAll(offer=>On(offer) is NativeTwBoardRole.Support or NativeTwBoardRole.Other&&!kept.Contains(offer)&&!Exempt(offer));
        return (removed,added);
        // Keeps existing offers of the role (lowest hash first, then board order) until the role holds `limit` kept offers or the surface is full; returns the
        // role's kept count.
        int Keep(NativeTwBoardRole role,int limit)
        {
            var count=kept.Count(offer=>On(offer)==role);
            foreach(var offer in board.Offers.Select((offer,index)=>(Offer:offer,Index:index))
                .Where(pair=>On(pair.Offer)==role&&!kept.Contains(pair.Offer)&&!Exempt(pair.Offer))
                .OrderBy(pair=>pair.Offer.Hash).ThenBy(pair=>pair.Index).Select(pair=>pair.Offer).ToArray())
            {
                if(count>=limit||Room()<=0)break;
                kept.Add(offer);count++;holding++;
            }
            return count;
        }
        // Fresh offers of the role (appended by the backfill); each one placed is kept.
        int Add(NativeTwBoardRole role,int count)
        {
            if(count<=0)return 0;
            var start=board.Offers.Count;
            backfill(surface,role,count);
            for(var index=start;index<board.Offers.Count;index++)
                if(kept.Add(board.Offers[index]))holding++;
            return board.Offers.Count-start;
        }
    }
    /// <summary>A War or Neighbour surface: fills its free slots up to <paramref name="target"/> with the roles in order. Returns how many were added.</summary>
    private static int Spill(NativeMissionBoard board,NativeTwBoardSurface surface,int target,int bound,Backfill backfill,params NativeTwBoardRole[] roles)
    {
        var added=0;
        foreach(var role in roles)
        {
            var free=Math.Min(target-Count(board,surface),bound-board.Offers.Count);
            if(free<=0)break;
            added+=backfill(surface,role,free);
        }
        return added;
    }
    /// <summary>The seed of one family's backfill stream on one board (<see cref="NativeDirectorPass.Stream"/>): the board's time and number, the market and the
    /// family key (FNV-1a, stable across processes). Independent of every other draw of the board.</summary>
    internal static ulong BackfillSeed(long now,uint board,ulong market,string family)
    {
        var key=14695981039346656037UL;
        foreach(var c in family){key^=c;key*=1099511628211UL;}
        return NativeDirectorRealised.Mix((ulong)now^NativeDirectorRealised.Mix(board)^NativeDirectorRealised.Mix(market^0x5741_5242_4143_4B46UL)^NativeDirectorRealised.Mix(key));
    }
    private static NativeTwBoardSurface? Surface(NativeMissionOffer offer)=>NativeMissionFamilies.Find(offer.Family) is {} family?SurfaceOf(family):null;
    private static int Count(NativeMissionBoard board,NativeTwBoardSurface surface)=>board.Offers.Count(offer=>Surface(offer)==surface);
    private static Dictionary<NativeTwBoardSurface,int> Counts(NativeMissionBoard board)=>Enum.GetValues<NativeTwBoardSurface>().ToDictionary(surface=>surface,surface=>Count(board,surface));
    /// <summary>The content of an offer two board offers must not share (a clone): family, giver, destination, target type, cargo, passenger type and the template
    /// variant without its count form (_Singular/_Plural). Quantities are left out (test mode sets them to one or two after the offer is drawn).</summary>
    internal static string Signature(NativeMissionOffer offer)=>string.Join('|',offer.Family,offer.GiverFaction.ToString(CultureInfo.InvariantCulture),
        offer.DestinationMarket.ToString(CultureInfo.InvariantCulture),offer.TargetTag,offer.CargoCommodity,offer.PassengerType,
        offer.Variant.EndsWith("_Singular",StringComparison.Ordinal)?offer.Variant[..^9]:offer.Variant.EndsWith("_Plural",StringComparison.Ordinal)?offer.Variant[..^7]:offer.Variant);
}
