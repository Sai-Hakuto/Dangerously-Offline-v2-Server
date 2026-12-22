using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The mission board logic (server.json <c>online.missions.logic</c>, docs/MISSION-LOGIC-SPEC.md 13.4). Off: today's passes, every board byte-identical
/// (the default until the owner signs off). Diversity: the slice-1 shaper (<see cref="NativeMissionDiversity"/>) runs after the passes and the event
/// offers. The type-first planner (slice 3) adds its own value when it exists.
/// </summary>
internal enum NativeMissionLogic{Off,Diversity}

/// <summary>Host-level mission switches read from server.json <c>online.missions</c> (one row each in <see cref="Settings.GameSettingsRegistry"/>). Absent block or member = off.</summary>
/// <param name="Logic">off (default) or diversity (docs/MISSION-LOGIC-SPEC.md slice 1: the board diversity shaper).</param>
/// <param name="Premiums">The far-star (board-applied families) and time-limit premiums on every offer (docs/MISSION-LOGIC-SPEC.md 11.2, NativeMissionPremiums); off (default): boards as before.</param>
/// <param name="SmuggleEvasion">The base chance in percent that a ship scan misses the cargo of a mission that fails on a scan (NativeSmuggleEvasion,
/// owner request 2026-11-23); 0 turns it off. Default 30.</param>
/// <param name="ScanDefenders">Defended planetary scans (docs/missions/SCAN-DEFENDERS.md, owner 2026-11-23): tier 7-8 scan offers name the skimmer twin scene,
/// pay +20%, carry return-leg pursuers, and their site crimes are covered (NativeScanSiteCover); off (default): boards as before.</param>
/// <param name="InSystemShare">The most in-system offers a board surface may hold, in percent of it (owner 2026-11-28, rule D12 of <see cref="NativeMissionDiversity"/>),
/// as far as offers to other systems can take their places; read only with <see cref="Logic"/> diversity. Default 30; 100 turns the rule off.</param>
public sealed record MissionSettings(string Logic="off",bool Premiums=false,int SmuggleEvasion=NativeSmuggleEvasion.DefaultBase,bool ScanDefenders=false,
    int InSystemShare=NativeMissionDiversity.DefaultInSystemShare,string Payout="balanced")
{
    internal static readonly string[] PayoutValues=["balanced","vanilla-like"];
    internal bool VanillaLike=>string.Equals(Payout,"vanilla-like",StringComparison.OrdinalIgnoreCase);
    /// <summary>The accepted values of <see cref="Logic"/>, in the registry's order.</summary>
    internal static readonly string[] LogicValues=["off","diversity"];
    internal NativeMissionLogic Mode=>Logic.Equals("diversity",StringComparison.OrdinalIgnoreCase)?NativeMissionLogic.Diversity:NativeMissionLogic.Off;
    public void Validate()
    {
        if(!PayoutValues.Contains(Payout,StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("online.missions.payout must be balanced or vanilla-like.");
        if(Logic is null||!LogicValues.Contains(Logic,StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("online.missions.logic must be one of: "+string.Join(", ",LogicValues)+".");
        if(SmuggleEvasion is <0 or >NativeSmuggleEvasion.Maximum)
            throw new InvalidDataException($"online.missions.smuggleEvasion must be 0..{NativeSmuggleEvasion.Maximum}.");
        if(InSystemShare is <0 or >100)
            throw new InvalidDataException("online.missions.inSystemShare must be 0..100.");
    }
}

/// <summary>Why the diversity shaper removed or refused an offer (docs/MISSION-LOGIC-SPEC.md 10.2; the stacking cap K3 of section 8.4; OnePerFamily: test mode's
/// one offer per mission type, owner 2026-12-03, spec 13.3).</summary>
internal enum NativeDiversityRule{None,Clone,LookAlike,Variant,Destination,Commodity,Giver,BlackBox,StackPerGiver,InSystem,OnePerFamily,GroundMix,LocalPower}

/// <summary>One parameter set of the diversity rules (docs/MISSION-LOGIC-SPEC.md 10.2): space (mission board and lounge) or ground (concourse terminal).</summary>
/// <param name="LookAlikes">D2: offers with one visible title to one destination system, per tab.</param>
/// <param name="VariantShare">D3: offers with one template name variant, as a share of the surface (at least <paramref name="VariantMinimum"/>).</param>
/// <param name="DestinationShare">D4: offers to one non-home destination system, as a share of the surface (at least <paramref name="DestinationMinimum"/>).</param>
/// <param name="CommodityCap">D5: offers of one group with one commodity.</param>
/// <param name="GiverShare">D6: one giver faction's share of the surface (at least two offers).</param>
/// <param name="BlackBoxes">D9: black-box recovery offers per board.</param>
/// <param name="StackPerGiver">K3: stack offers per giver faction (<paramref name="StackPerSmallGiver"/> when the giver has fewer than three offers on the surface).</param>
internal sealed record NativeDiversityParameters(int LookAlikes,double VariantShare,int VariantMinimum,double DestinationShare,int DestinationMinimum,int CommodityCap,
    double GiverShare,int BlackBoxes,int StackPerGiver,int StackPerSmallGiver)
{
    /// <summary>POLICY (spec 10.2, space column).</summary>
    internal static readonly NativeDiversityParameters Space=new(2,0.15,2,0.25,3,2,0.45,2,2,1);
    /// <summary>POLICY (spec 10.2, ground column: the settlement lock already forces distinct settlements; same title and system at most two).</summary>
    internal static readonly NativeDiversityParameters Ground=new(2,0.20,2,0.30,2,2,0.45,2,2,1);
}

/// <summary>
/// The board diversity shaper (docs/MISSION-LOGIC-SPEC.md slice 1, section 10; owner rules R2 and R3, the stacking rule R8). It runs on a generated board
/// after every pass and the event offers, before the war shaping (<see cref="NativeTwBoards.Shape"/>), only with <see cref="NativeMissionLogic.Diversity"/>.
/// <list type="bullet">
/// <item>It removes clones (D1), look-alikes past their cap (D2: same visible title to one system per tab), offers past the cap of one template name (D3, only for a family that shows two or more names on the surface),
/// of one non-home destination system (D4), of one (group, commodity) (D5), of one giver faction (D6) and black-box recoveries past two per board (D9).
/// Which offers stay is decided without a draw: per giver in turn (each giver's first offer before any giver's second), board order inside that.</item>
/// <item>Stacking (R8, D11, hard rule): wing mining, wing supply and wing delivery offers (<see cref="Stack"/>) never count against each other or anything else in D2, D3,
/// D5 and D6; they are capped per giver (K3: two, one for a giver with fewer than three offers on the surface), never per commodity. D1 still applies,
/// with the quantity and the reward in the clone test (two offers of one giver for one commodity differ in quantity or reward).</item>
/// <item>The freed slots of a surface are refilled through the board's backfill from enabled families of other groups on that surface (then, for slots still
/// free, of the groups that lost offers), each new offer checked against the same rules. Its draws come from per-family streams of their own, so every kept offer is byte-identical to the board without
/// the shaper, and a surface never ends above its count before the shaping.</item>
/// <item>A surface that ends below <see cref="FloorShare"/> of its count before the shaping gets removed offers back, relaxing D4, then D3, then D2 (never
/// D1, never K3, never D5, D6, D9); logged as missions/diversity.relaxed.</item>
/// <item>Space (mission board, lounge) and ground (concourse terminal) use their own parameter sets (<see cref="NativeDiversityParameters"/>).</item>
/// <item>In-system share (D12, owner 2026-11-28: in-system missions 30% or less of all offers; only with no populated system near do boards switch to in-system
/// missions): last of all, on every surface on its own (space and ground are separate tracks, spec 5), offers that send the commander to a place in the giver's
/// own system (<see cref="InSystem"/>) above <c>inSystemShare</c> percent of the surface are swapped for offers to other systems drawn through the refill (each
/// checked against every rule). An in-system offer leaves only when such an offer takes its place, so the surface keeps its size: where the neighbourhood
/// has no more candidates (no populated system in reach, or too few for the D4 cap of a quarter per destination system), the in-system offers stay. Stack
/// offers, home hand-ins (S-IN, S-MINE, S-AID), the factional war (S-WAR, spec 11.1: 100% home) and the offers outside the quotas are never counted or
/// swapped. In test mode too (owner 2026-12-03), on the one-per-type surface, with a same-family swap (see the test-mode item).</item>
/// <item>Test mode (spec 13.3): only D1, D2 and D9 (and K3) apply, plus one offer per mission type (owner 2026-12-03, <see cref="NativeDiversityRule.OnePerFamily"/>):
/// at most one offer of each family per surface among the offers inside the quotas, the family's first (always kept, so every enabled family keeps an offer);
/// the stack families too (the stacking rule R8 protects normal boards only); the slots it frees are not refilled. D12 then applies on that small surface,
/// but each in-system offer is swapped only for an away offer of its own family (a family with no away variant keeps its in-system offer), so every family
/// still holds exactly one offer.</item>
/// <item>Concourse family mix (D13, docs/v2/MISSION-FAMILY-REVIEW-1220.md): after D12, on the ground surface of a normal board, offers of a family above its
/// official share (<see cref="NativeOnFootBoardMix"/>) are swapped one by one for offers of the family furthest below its share, through the refill (every
/// rule checked); a swap happens only when the newcomer is placed, so the surface keeps its size. Not in test mode.</item>
/// <item>Thargoid-war, event, broker, colony steward and NPC offers are outside the quotas: only D1 and D2 apply to them (spec 13.1, 13.4). The AX test presets
/// and reserved offers are never removed.</item>
/// </list>
/// Not in slice 1 (spec 15): distance-band shares (slice 2), justified groups and context weights (slice 3), D7, D8, D10.
/// </summary>
internal static class NativeMissionDiversity
{
    /// <summary>POLICY (spec 10.2): a surface the rules leave below this share of its count gets removed offers back, relaxing D4, D3, D2 in that order.</summary>
    internal const double FloorShare=0.6;
    /// <summary>POLICY (owner 2026-11-28, server.json online.missions.inSystemShare): the most in-system offers per board surface, in percent (D12).</summary>
    internal const int DefaultInSystemShare=30;
    /// <summary>Groups whose jobs are done at home by design (spec 11.1: hand-in at the giver; the factional war 100% home): never counted by D12.</summary>
    private static readonly HashSet<string> HomeGroups=new(StringComparer.Ordinal){"S-IN","S-MINE","S-AID","S-WAR"};
    /// <summary>The black-box mission cargo (<see cref="NativeSalvageFamily.Cargo"/>).</summary>
    internal const string BlackBox="USSCargoBlackBox";
    /// <summary>Stack families (spec 8.4 K2): wing mining and wing supply; the wing delivery only for a good of the stack set.</summary>
    private static readonly HashSet<string> StackFamilies=new(StringComparer.Ordinal){"MiningWing","CollectWing","DeliveryWing"};

    /// <summary>Adds up to <paramref name="count"/> new offers of <paramref name="families"/> that list on <paramref name="surface"/>; each placed offer is
    /// kept only when <paramref name="admit"/> says so. Returns how many stayed. Supplied by the board (<see cref="NativeMissionServices"/>).</summary>
    internal delegate int Refill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit);

    /// <summary>What the shaper did to one board (diagnostics and tests).</summary>
    internal sealed record Result(IReadOnlyDictionary<NativeDiversityRule,int> Removed,IReadOnlyDictionary<NativeTwBoardSurface,int> Refilled,
        IReadOnlyDictionary<NativeTwBoardSurface,int> Restored,IReadOnlyDictionary<NativeTwBoardSurface,(int Before,int After)> Counts)
    {
        internal int RemovedTotal=>Removed.Values.Sum();
    }

    /// <summary>The family group of spec 8.1 (space) and 9.2 (ground): what the player perceives as one kind of job. "OUT" for families outside the
    /// shaper (Thargoid war, NPC givers, broker, colony steward).</summary>
    internal static string Group(NativeMissionFamily family)
    {
        var key=family.Key;
        bool Has(string part)=>key.Contains(part,StringComparison.OrdinalIgnoreCase);
        if(NativeThargoidWarFamilies.Member(family)||family.NpcGiver||family is NativeShadowBrokerFamily or NativeColonyStewardFamily)return Outside;
        if(family.OnFootBoard)
        {
            if(Has("Defence"))return "G-DEF";
            if(Has("Heist"))return "G-HEIST";
            if(Has("Hack"))return "G-HACK";
            if(Has("Sabotage"))return "G-SAB";
            if(Has("Salvage")||Has("Reboot")||Has("Restore"))return "G-SALV";
            if(Has("Assassinat")||Has("Onslaught")||Has("Massacre")||Has("Kill"))return Has("Illegal")?"G-KILL-ILLEGAL":"G-KILL";
            if(Has("Collect")||Has("Deliver")||Has("Smuggle")||Has("Contact")||Has("Carry"))return "G-CARRY";
            return "G-"+NativeOnFootBoardTabs.Of(family);
        }
        if(family.PassengerBoard)
        {
            if(Has("Sightseeing"))return "L-SIGHT";
            if(Has("LongDistance")||Has("Expedition"))return "L-FAR";
            if(Has("Evacuation")||Has("Wounded")||Has("Medical")||Has("Refugee")||Has("Leaving")||Has("Extraction"))return "L-EVAC";
            if(Has("VIP"))return "L-VIP";
            return "L-BULK";
        }
        if(Has("Megaship")||Has("PlanetaryScan")||Has("Skimmer")||Has("RescuePlanet"))return "S-OPS";
        if(Has("LostCargo")||Has("Salvage")||Has("Rescue"))return "S-REC";
        if(Has("MassacreConflict")||Has("MassacreWar"))return "S-WAR";
        if(Has("Massacre")||Has("Assassinat"))return Has("Illegal")?"S-BLK":"S-PIR";
        if(Has("Smuggle"))return "S-SMUG";
        if(Has("Courier"))return "S-DATA";
        if(Has("Mining"))return "S-MINE";
        if(Has("AltruismCredits"))return "S-AID";
        if(Has("Collect")||Has("Altruism"))return "S-IN";
        if(Has("Delivery"))return "S-OUT";
        if(Has("Evacuation"))return "S-EVAC";
        return "S-"+key;
    }
    internal const string Outside="OUT";
    private static readonly string[] Known=["S-OUT","S-IN","S-MINE","S-DATA","S-SMUG","S-REC","S-PIR","S-WAR","S-BLK","S-OPS","S-AID","S-EVAC",
        "L-BULK","L-VIP","L-EVAC","L-SIGHT","L-FAR","G-KILL","G-KILL-ILLEGAL","G-DEF","G-HEIST","G-HACK","G-SAB","G-SALV","G-CARRY",Outside];
    /// <summary>Whether <see cref="Group"/> placed the family in a named group of the spec (a test pins every family).</summary>
    internal static bool KnownGroup(NativeMissionFamily family)=>Known.Contains(Group(family));

    /// <summary>A stack offer (spec 8.4 K2; coordinator decision 2026-11-19, owner rule R8): every wing mining, wing supply and wing delivery offer with a
    /// cargo, whatever the good (cheap goods stack too: a couple of thousand tonnes). Decided from the offer alone (no index), so stacking survives without
    /// the context index; K3 caps them per giver.</summary>
    internal static bool Stack(NativeMissionOffer offer)=>offer.CargoCommodity.Length>0&&StackFamilies.Contains(offer.Family);

    /// <summary>Offers outside the shaper's quotas (Thargoid war, events, broker, colony steward, NPC givers; spec 13.1, 13.4): only D1 and D2 apply.</summary>
    private static bool Exempt(NativeMissionOffer offer,NativeMissionFamily? family)=>family is null||Group(family)==Outside||offer.Event is not null||Untouchable(offer);
    /// <summary>Offers the shaper never removes: the AX interceptor test presets (<see cref="NativeTwBoards.Exempt"/>) and reserved offers.</summary>
    private static bool Untouchable(NativeMissionOffer offer)=>NativeTwBoards.Exempt(offer)||offer.ReservedFrom!=0;

    /// <summary>The visible title of an offer (spec 10.1): the template name variant without its count form, plus the cargo (the mission-critical cargo of a
    /// recovery job; the list row of a delivery, supply or mining job names its commodity too), the target type of a kill job and the passenger profession
    /// of a lounge offer.</summary>
    internal static string Title(NativeMissionFamily family,NativeMissionOffer offer)
    {
        var group=Group(family);
        var target=group is "S-PIR" or "S-BLK" or "S-WAR" or "G-KILL" or "G-KILL-ILLEGAL"?offer.TargetTag:"";
        return Template(family,offer)+"|"+offer.CargoCommodity+"|"+target+"|"+(family.PassengerBoard?offer.PassengerType:"");
    }
    private static string Template(NativeMissionFamily family,NativeMissionOffer offer)
    {
        var name=family.TemplateFor(offer);
        return name.EndsWith("_Singular",StringComparison.Ordinal)?name[..^9]:name.EndsWith("_Plural",StringComparison.Ordinal)?name[..^7]:name;
    }
    /// <summary>The clone key (D1): <see cref="NativeTwBoards.Signature"/>, plus quantity and reward for a stack offer (K3: two offers of one giver for one
    /// commodity differ in quantity or reward option).</summary>
    internal static string CloneKey(NativeMissionOffer offer)=>Stack(offer)
        ?NativeTwBoards.Signature(offer)+"|"+offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)+"|"+offer.BaseReward.ToString("R",CultureInfo.InvariantCulture)
        :NativeTwBoards.Signature(offer);
    private static bool Home(NativeMissionOffer offer)=>offer.DestinationSystem==0||(offer.DestinationSystem&FactionIdentity.SystemMask)==(offer.GiverSystem&FactionIdentity.SystemMask);
    /// <summary>D12: an offer that sends the commander to a place in the giver's own system (its destination or target system is the giver's), counted against the
    /// in-system share; never a stack offer, an offer outside the quotas, a home hand-in or a war-zone job (<see cref="HomeGroups"/>), or one without a destination.</summary>
    internal static bool InSystem(NativeMissionOffer offer)=>offer.DestinationSystem!=0&&Home(offer)&&NativeMissionFamilies.Find(offer.Family) is {} family
        &&!Exempt(offer,family)&&!Stack(offer)&&!HomeGroups.Contains(Group(family));

    /// <summary>
    /// The running counts of one board and the rule test (<see cref="Check"/>). Caps are fixed from the board as it was before the shaping.
    /// </summary>
    internal sealed class Tally
    {
        private readonly bool test;private readonly int givers;
        private readonly Dictionary<NativeTwBoardSurface,int> size=[];
        private readonly Dictionary<(NativeTwBoardSurface,ulong),int> giverSize=[];
        private readonly HashSet<string> clones=new(StringComparer.Ordinal);
        private readonly Dictionary<string,int> counts=new(StringComparer.Ordinal);
        /// <summary>The template names each family has shown on each surface (the board before the shaping, then every offer kept or refilled).</summary>
        private readonly Dictionary<(NativeTwBoardSurface,string),HashSet<string>> names=[];
        private int blackBoxes;

        /// <param name="original">The board before the shaping (fixes the surface sizes the shares apply to).</param>
        /// <param name="givers">The board's giver factions (D6 applies from two).</param>
        /// <param name="test">Test mode: only D1, D2, D9, K3 and one offer per family.</param>
        internal Tally(IEnumerable<NativeMissionOffer> original,int givers,bool test)
        {
            this.test=test;this.givers=givers;
            foreach(var offer in original)
            {
                if(NativeMissionFamilies.Find(offer.Family) is not {} family)continue;
                var surface=NativeTwBoards.SurfaceOf(family);
                size[surface]=size.GetValueOrDefault(surface)+1;
                giverSize[(surface,offer.GiverFaction)]=giverSize.GetValueOrDefault((surface,offer.GiverFaction))+1;
                Name(surface,family,offer);
            }
        }
        private void Name(NativeTwBoardSurface surface,NativeMissionFamily family,NativeMissionOffer offer)
        {
            if(!names.TryGetValue((surface,family.Key),out var set))names[(surface,family.Key)]=set=new(StringComparer.Ordinal);
            set.Add(Template(family,offer));
        }
        /// <summary>D3 (coordinator decision 2026-11-19, spec section 16): the name cap is about variety across name variants, so it applies only to a family
        /// that has shown at least two template names on the surface; a single-name family (PassengerVIP) is limited by D2, D5 and D6 alone.</summary>
        internal bool Varies(NativeTwBoardSurface surface,NativeMissionFamily family)=>names.TryGetValue((surface,family.Key),out var set)&&set.Count>=2;
        internal int Size(NativeTwBoardSurface surface)=>size.GetValueOrDefault(surface);
        internal static NativeDiversityParameters Parameters(NativeTwBoardSurface surface)=>surface==NativeTwBoardSurface.OnFoot?NativeDiversityParameters.Ground:NativeDiversityParameters.Space;
        /// <summary>Offers of a giver on a surface counted for D6 so far.</summary>
        internal int GiverCount(NativeTwBoardSurface surface,ulong giver)=>counts.GetValueOrDefault(Key("giver",surface,giver.ToString(CultureInfo.InvariantCulture)));
        internal bool GiverRule(NativeTwBoardSurface surface)=>!test&&givers>=2;

        /// <summary>The first rule <paramref name="offer"/> would break against the offers counted so far (<see cref="NativeDiversityRule.None"/>: none).
        /// <paramref name="relaxed"/>: rules not applied (the relaxation order D4, D3, D2).</summary>
        internal NativeDiversityRule Check(NativeMissionOffer offer,IReadOnlySet<NativeDiversityRule>? relaxed=null)
        {
            if(NativeMissionFamilies.Find(offer.Family) is not {} family||Untouchable(offer))return NativeDiversityRule.None;
            bool On(NativeDiversityRule rule)=>relaxed is null||!relaxed.Contains(rule);
            if(clones.Contains(CloneKey(offer)))return NativeDiversityRule.Clone;
            var surface=NativeTwBoards.SurfaceOf(family);var parameters=Parameters(surface);var total=Size(surface);
            var exempt=Exempt(offer,family);var stack=!exempt&&Stack(offer);
            // Test mode, one offer per mission type (owner 2026-12-03): a second offer of a family inside the quotas on this surface, stack families included.
            var second=test&&!exempt&&Count("family",surface,family.Key)>=1;
            if(stack)
            {
                if(second)return NativeDiversityRule.OnePerFamily;
                var cap=giverSize.GetValueOrDefault((surface,offer.GiverFaction))<3?parameters.StackPerSmallGiver:parameters.StackPerGiver;
                return Count("stack",surface,offer.GiverFaction.ToString(CultureInfo.InvariantCulture))>=cap?NativeDiversityRule.StackPerGiver:NativeDiversityRule.None;
            }
            var system=(offer.DestinationSystem&FactionIdentity.SystemMask).ToString(CultureInfo.InvariantCulture);
            if(On(NativeDiversityRule.LookAlike)&&Count("look",surface,family.CategoryOf(offer).ToString(CultureInfo.InvariantCulture),Title(family,offer),system)>=parameters.LookAlikes)
                return NativeDiversityRule.LookAlike;
            if(exempt)return NativeDiversityRule.None;
            if(offer.CargoCommodity==BlackBox&&blackBoxes>=parameters.BlackBoxes)return NativeDiversityRule.BlackBox;
            if(test)return second?NativeDiversityRule.OnePerFamily:NativeDiversityRule.None;
            if(On(NativeDiversityRule.Variant)&&Varies(surface,family)&&Count("variant",surface,Template(family,offer))>=Math.Max(parameters.VariantMinimum,(int)Math.Floor(parameters.VariantShare*total)))
                return NativeDiversityRule.Variant;
            if(On(NativeDiversityRule.Destination)&&!Home(offer)
                &&Count("destination",surface,system)>=Math.Max(parameters.DestinationMinimum,(int)Math.Floor(parameters.DestinationShare*total)))
                return NativeDiversityRule.Destination;
            if(offer.CargoCommodity.Length>0&&Count("commodity",surface,Group(family),offer.CargoCommodity)>=parameters.CommodityCap)return NativeDiversityRule.Commodity;
            if(GiverRule(surface)&&GiverCount(surface,offer.GiverFaction)>=GiverCap(surface))return NativeDiversityRule.Giver;
            return NativeDiversityRule.None;
        }
        /// <summary>D6: no giver above <see cref="NativeDiversityParameters.GiverShare"/> of the surface (at least two offers).</summary>
        internal int GiverCap(NativeTwBoardSurface surface,int? actualSize=null)=>Math.Max(2,(int)Math.Ceiling(Parameters(surface).GiverShare*(actualSize??Size(surface))));
        /// <summary>Counts an offer the board keeps.</summary>
        internal void Add(NativeMissionOffer offer)=>Count(offer,1);
        /// <summary>Uncounts an offer counted by <see cref="Add"/> that D12 swaps out (the template names it showed stay known).</summary>
        internal void Remove(NativeMissionOffer offer)=>Count(offer,-1);
        private void Count(NativeMissionOffer offer,int delta)
        {
            if(NativeMissionFamilies.Find(offer.Family) is not {} family)return;
            if(delta>0)clones.Add(CloneKey(offer));else clones.Remove(CloneKey(offer));
            var surface=NativeTwBoards.SurfaceOf(family);var exempt=Exempt(offer,family);
            if(!exempt)Bump("family",surface,delta,family.Key);
            if(!exempt&&Stack(offer)){Bump("stack",surface,delta,offer.GiverFaction.ToString(CultureInfo.InvariantCulture));return;}
            var system=(offer.DestinationSystem&FactionIdentity.SystemMask).ToString(CultureInfo.InvariantCulture);
            Bump("look",surface,delta,family.CategoryOf(offer).ToString(CultureInfo.InvariantCulture),Title(family,offer),system);
            if(exempt)return;
            if(offer.CargoCommodity==BlackBox)blackBoxes+=delta;
            if(delta>0)Name(surface,family,offer);
            Bump("variant",surface,delta,Template(family,offer));
            if(!Home(offer))Bump("destination",surface,delta,system);
            if(offer.CargoCommodity.Length>0)Bump("commodity",surface,delta,Group(family),offer.CargoCommodity);
            Bump("giver",surface,delta,offer.GiverFaction.ToString(CultureInfo.InvariantCulture));
        }
        /// <summary>Whether the offer counts for the giver share (D6): not a stack offer and not outside the shaper.</summary>
        internal static bool CountsForGiver(NativeMissionOffer offer)=>NativeMissionFamilies.Find(offer.Family) is {} family&&!Exempt(offer,family)&&!Stack(offer);
        private static string Key(string rule,NativeTwBoardSurface surface,params string[] parts)=>rule+"|"+surface+"|"+string.Join('|',parts);
        private int Count(string rule,NativeTwBoardSurface surface,params string[] parts)=>counts.GetValueOrDefault(Key(rule,surface,parts));
        private void Bump(string rule,NativeTwBoardSurface surface,int delta,params string[] parts){var key=Key(rule,surface,parts);counts[key]=counts.GetValueOrDefault(key)+delta;}
    }

    /// <summary>
    /// The keep/remove decision for a board (no draw): offers in the order "each giver's n-th offer before any giver's (n+1)-th, board order inside",
    /// test mode's protected first offer of each family first (the first inside the quotas and the first outside them each). Returns the kept tally and the removed offers with their rule, in board order.
    /// </summary>
    internal static (Tally Tally,List<(NativeMissionOffer Offer,int Index,NativeDiversityRule Rule)> Removed) Select(IReadOnlyList<NativeMissionOffer> offers,int givers,bool test)
    {
        var tally=new Tally(offers,givers,test);
        var ordinal=new Dictionary<ulong,int>();var protectedFamilies=new HashSet<string>(StringComparer.Ordinal);
        var order=offers.Select((offer,index)=>
        {
            var rank=ordinal.GetValueOrDefault(offer.GiverFaction);ordinal[offer.GiverFaction]=rank+1;
            var first=test&&protectedFamilies.Add(Exempt(offer,NativeMissionFamilies.Find(offer.Family))?offer.Family+"|"+Outside:offer.Family);
            return (Offer:offer,Index:index,Rank:first?-1:rank);
        }).OrderBy(item=>item.Rank).ThenBy(item=>item.Index).ToArray();
        var removed=new List<(NativeMissionOffer,int,NativeDiversityRule)>();
        foreach(var (offer,index,rank) in order)
        {
            var rule=rank<0?NativeDiversityRule.None:tally.Check(offer);
            if(rule==NativeDiversityRule.None)tally.Add(offer);else removed.Add((offer,index,rule));
        }
        removed.Sort((a,b)=>a.Item2.CompareTo(b.Item2));
        return (tally,removed);
    }

    /// <summary>Applies the shaper to a generated board (see the class summary). <paramref name="refill"/>: the board's source of new offers (null: nothing is
    /// added, as in a unit test of the removal alone). <paramref name="enabled"/>: the enabled families in their fixed order.</summary>
    /// <param name="inSystemShare">D12 in percent; 100 (the default) does not apply it (the board passes 100 when no populated system is in reach).</param>
    /// <param name="away">D12's source of offers to other systems (the board gives it streams of its own); null: <paramref name="refill"/>.</param>
    /// <param name="mix">D13's source of offers (the board gives it streams of its own); null: D13 does not apply.</param>
    /// <param name="hotspot">D14's source of mining hotspot offers (streams of its own; only hot givers offer); null: D14 does not apply.</param>
    internal static Result Shape(NativeMissionBoard board,int givers,bool test,IReadOnlyList<NativeMissionFamily> enabled,Refill? refill=null,int inSystemShare=100,Refill? away=null,Refill? mix=null,
        Refill? hotspot=null,ulong localPower=0,Refill? localRefill=null)
    {
        var original=board.Offers.ToList();
        var surfaces=Enum.GetValues<NativeTwBoardSurface>();
        var before=surfaces.ToDictionary(surface=>surface,surface=>original.Count(offer=>SurfaceOf(offer)==surface));
        var (tally,removed)=Select(original,givers,test);
        var removedSet=new HashSet<NativeMissionOffer>(removed.Select(item=>item.Offer),ReferenceEqualityComparer.Instance);
        board.Offers.RemoveAll(removedSet.Contains);
        var refilled=surfaces.ToDictionary(surface=>surface,_=>0);var restored=surfaces.ToDictionary(surface=>surface,_=>0);
        // Refill: per surface, the freed count. First from families of groups that lost nothing (the rarest group on the surface first), and among them the
        // givers the surface lacks (D6: every faction gets an offer when the surface holds at least two per giver); then, for what is still free, also from the
        // groups that lost offers: every refill passes the same rules, so no look-alike, name, cargo or black box comes back past its cap.
        if(refill is not null)
            foreach(var surface in surfaces)
            {
                // Test mode: the slots one-per-type freed are not refilled (the board is meant to shrink to one offer per type), and only families the surface
                // lacks are asked (any other is refused as a second offer of its family).
                var freed=removed.Count(item=>SurfaceOf(item.Offer)==surface&&item.Rule!=NativeDiversityRule.OnePerFamily);
                if(freed==0)continue;
                var present=test?board.Offers.Where(offer=>SurfaceOf(offer)==surface&&!Exempt(offer,NativeMissionFamilies.Find(offer.Family))).Select(offer=>offer.Family).ToHashSet(StringComparer.Ordinal)
                    :new HashSet<string>(StringComparer.Ordinal);
                var lost=removed.Where(item=>SurfaceOf(item.Offer)==surface).Select(item=>NativeMissionFamilies.Find(item.Offer.Family) is {} family?Group(family):"").ToHashSet(StringComparer.Ordinal);
                var held=board.Offers.Where(offer=>SurfaceOf(offer)==surface&&NativeMissionFamilies.Find(offer.Family) is not null)
                    .GroupBy(offer=>Group(NativeMissionFamilies.Find(offer.Family)!)).ToDictionary(group=>group.Key,group=>group.Count(),StringComparer.Ordinal);
                var candidates=enabled.Select((family,index)=>(Family:family,Index:index))
                    .Where(item=>NativeTwBoards.SurfaceOf(item.Family)==surface&&!item.Family.NpcGiver&&Group(item.Family)!=Outside&&!present.Contains(item.Family.Key))
                    .OrderBy(item=>held.GetValueOrDefault(Group(item.Family))).ThenBy(item=>item.Index).Select(item=>item.Family).ToArray();
                var others=candidates.Where(family=>!lost.Contains(Group(family))).ToArray();
                var same=candidates.Where(family=>lost.Contains(Group(family))).ToArray();
                bool Admit(NativeMissionOffer offer,bool lacking,bool away)
                {
                    if(lacking&&(!Tally.CountsForGiver(offer)||tally.GiverCount(surface,offer.GiverFaction)>0))return false;
                    if(away&&Home(offer))return false;
                    if(tally.Check(offer)!=NativeDiversityRule.None)return false;
                    tally.Add(offer);return true;
                }
                var presentGivers=board.Offers.Where(offer=>SurfaceOf(offer)==surface&&Tally.CountsForGiver(offer)).Select(offer=>offer.GiverFaction).Distinct().Count();
                var put=0;
                if(others.Length>0&&tally.GiverRule(surface)&&tally.Size(surface)>=2*givers&&presentGivers<givers)
                    put+=refill(surface,others,Math.Min(freed,givers-presentGivers),offer=>Admit(offer,lacking:true,away:false));
                // Owner rule R4 («слишком много миссий внутри одной и той же системы»): on the mission board a refill to another system first (the lounge has too
                // few families to afford the refused draws; the band shares themselves are slice 2).
                if(put<freed&&others.Length>0&&surface==NativeTwBoardSurface.Ship)put+=refill(surface,others,freed-put,offer=>Admit(offer,lacking:false,away:true));
                if(put<freed&&others.Length>0)put+=refill(surface,others,freed-put,offer=>Admit(offer,lacking:false,away:false));
                if(put<freed&&same.Length>0)put+=refill(surface,same,freed-put,offer=>Admit(offer,lacking:false,away:false));
                refilled[surface]=put;
            }
        // Relaxation (spec 10.2): smaller rather than repetitive down to the floor, then D4, D3 and D2 are relaxed in turn for the removed offers.
        var back=new HashSet<NativeMissionOffer>(ReferenceEqualityComparer.Instance);
        var relaxations=new[]{NativeDiversityRule.Destination,NativeDiversityRule.Variant,NativeDiversityRule.LookAlike};
        foreach(var surface in surfaces)
        {
            // Test mode: the floor applies to the surface after one-per-type (otherwise every test board would relax and bring back outside look-alikes).
            var floor=(int)Math.Ceiling(FloorShare*(before[surface]-(test?removed.Count(item=>SurfaceOf(item.Offer)==surface&&item.Rule==NativeDiversityRule.OnePerFamily):0)));
            var relaxed=new HashSet<NativeDiversityRule>();
            foreach(var rule in relaxations)
            {
                if(board.Offers.Count(offer=>SurfaceOf(offer)==surface)+restored[surface]>=floor)break;
                relaxed.Add(rule);
                foreach(var item in removed.Where(item=>SurfaceOf(item.Offer)==surface&&relaxations.Contains(item.Rule)&&!back.Contains(item.Offer)))
                {
                    if(board.Offers.Count(offer=>SurfaceOf(offer)==surface)+restored[surface]>=floor)break;
                    // One mission per settlement: a refill may have taken the settlement this offer held.
                    if(NativeMissionContext.HoldsSettlement(item.Offer)&&board.Offers.Concat(back).Any(offer=>NativeMissionContext.HoldsSettlement(offer)&&offer.DestinationMarket==item.Offer.DestinationMarket))
                        continue;
                    if(tally.Check(item.Offer,relaxed)!=NativeDiversityRule.None)continue;
                    tally.Add(item.Offer);back.Add(item.Offer);restored[surface]++;
                }
            }
            if(relaxed.Count>0)
                OfflineDiagnostics.Current?.Write("info","missions","diversity.relaxed","A board surface was below its floor after the diversity rules; removed offers came back with relaxed rules.",
                    new Dictionary<string,string?>{["surface"]=surface.ToString(),["relaxed"]=string.Join(",",relaxed),["restored"]=restored[surface].ToString(CultureInfo.InvariantCulture),
                        ["before"]=before[surface].ToString(CultureInfo.InvariantCulture),["floor"]=floor.ToString(CultureInfo.InvariantCulture)});
        }
        if(back.Count>0)
        {
            // Restored offers go back to their board positions among the kept ones; the refilled offers stay after them.
            var kept=new HashSet<NativeMissionOffer>(board.Offers,ReferenceEqualityComparer.Instance);
            var fresh=board.Offers.Where(offer=>!original.Contains(offer,ReferenceEqualityComparer.Instance)).ToList();
            board.Offers.Clear();
            board.Offers.AddRange(original.Where(offer=>kept.Contains(offer)||back.Contains(offer)));
            board.Offers.AddRange(fresh);
        }
        // D12 (owner 2026-11-28): last, on the surface as it now stands, in-system offers above the share are swapped for offers to other systems. One in-system
        // offer leaves for each offer the refill places elsewhere (every rule checked), the latest in board order first (refilled ones before the generated
        // ones), so the surface keeps its size and a neighbourhood without candidates keeps its in-system offers.
        var swapped=surfaces.ToDictionary(surface=>surface,_=>0);
        away??=refill;
        void Swapped(NativeTwBoardSurface surface,int inSystem,int put,int excess,int size)=>OfflineDiagnostics.Current?.Write("info","missions","diversity.insystem",
            "In-system offers above the share were swapped for offers to other systems (docs/MISSION-LOGIC-SPEC.md D12).",
            new Dictionary<string,string?>{["surface"]=surface.ToString(),["share"]=inSystemShare.ToString(CultureInfo.InvariantCulture),
                ["inSystem"]=inSystem.ToString(CultureInfo.InvariantCulture),["swapped"]=put.ToString(CultureInfo.InvariantCulture),
                ["unswapped"]=(excess-put).ToString(CultureInfo.InvariantCulture),["size"]=size.ToString(CultureInfo.InvariantCulture)});
        if(away is not null&&!test&&inSystemShare is >=0 and <100)
            foreach(var surface in surfaces)
            {
                var held=board.Offers.Where(offer=>SurfaceOf(offer)==surface).ToList();
                var inside=held.Where(InSystem).ToList();
                var excess=inside.Count-(int)Math.Floor(inSystemShare*held.Count/100.0);
                if(excess<=0)continue;
                var families=enabled.Where(family=>NativeTwBoards.SurfaceOf(family)==surface&&!family.NpcGiver&&Group(family)!=Outside).ToArray();
                if(families.Length==0)continue;
                var fresh=new List<NativeMissionOffer>();
                var put=away(surface,families,excess,offer=>
                {
                    if(Home(offer)||tally.Check(offer)!=NativeDiversityRule.None)return false;
                    tally.Add(offer);fresh.Add(offer);return true;
                });
                if(put<=0)continue;
                var generated=new HashSet<NativeMissionOffer>(original,ReferenceEqualityComparer.Instance);
                var cut=new HashSet<NativeMissionOffer>(inside.Select((offer,order)=>(Offer:offer,Order:order)).OrderBy(item=>generated.Contains(item.Offer)?1:0)
                    .ThenByDescending(item=>item.Order).Take(put).Select(item=>item.Offer),ReferenceEqualityComparer.Instance);
                board.Offers.RemoveAll(cut.Contains);
                foreach(var offer in cut){tally.Remove(offer);if(generated.Contains(offer))removed.Add((offer,original.FindIndex(value=>ReferenceEquals(value,offer)),NativeDiversityRule.InSystem));}
                swapped[surface]=put;refilled[surface]+=put-cut.Count(offer=>!generated.Contains(offer));
                Swapped(surface,inside.Count,put,excess,held.Count);
            }
        // D12 in test mode (owner 2026-12-03: «не больше 30% может работать и вместе с правилом что не больше одной миссии одного типа»): on the one-per-type
        // surface, each in-system offer (the same order: refilled ones, then the latest generated ones) is swapped only for an away offer of its own family, so
        // no family gets a second offer or loses its only one; a family with no away offer keeps its in-system offer and the next candidate is tried.
        else if(away is not null&&test&&inSystemShare is >=0 and <100)
            foreach(var surface in surfaces)
            {
                var held=board.Offers.Where(offer=>SurfaceOf(offer)==surface).ToList();
                var inside=held.Where(InSystem).ToList();
                var excess=inside.Count-(int)Math.Floor(inSystemShare*held.Count/100.0);
                if(excess<=0)continue;
                var generated=new HashSet<NativeMissionOffer>(original,ReferenceEqualityComparer.Instance);
                var cut=new List<NativeMissionOffer>();
                foreach(var offer in inside.Select((offer,order)=>(Offer:offer,Order:order)).OrderBy(item=>generated.Contains(item.Offer)?1:0)
                    .ThenByDescending(item=>item.Order).Select(item=>item.Offer))
                {
                    if(cut.Count>=excess)break;
                    if(enabled.FirstOrDefault(family=>family.Key==offer.Family) is not {} family||family.NpcGiver||Group(family)==Outside||NativeTwBoards.SurfaceOf(family)!=surface)continue;
                    // The family's in-system offer is uncounted while its replacement is judged (one per type), and counted again when none is placed.
                    tally.Remove(offer);
                    var placed=away(surface,[family],1,candidate=>
                    {
                        if(candidate.Family!=offer.Family||Home(candidate)||tally.Check(candidate)!=NativeDiversityRule.None)return false;
                        tally.Add(candidate);return true;
                    });
                    if(placed>0)cut.Add(offer);else tally.Add(offer);
                }
                if(cut.Count==0)continue;
                var gone=new HashSet<NativeMissionOffer>(cut,ReferenceEqualityComparer.Instance);
                board.Offers.RemoveAll(gone.Contains);
                foreach(var offer in cut)if(generated.Contains(offer))removed.Add((offer,original.FindIndex(value=>ReferenceEquals(value,offer)),NativeDiversityRule.InSystem));
                swapped[surface]=cut.Count;refilled[surface]+=cut.Count-cut.Count(offer=>!generated.Contains(offer));
                Swapped(surface,inside.Count,cut.Count,excess,held.Count);
            }
        // Finish the ship and lounge surfaces before touching concourse jobs. The on-foot mix can
        // change settlement availability and must not affect the other surfaces' replacement draws.
        void LocalShare(NativeTwBoardSurface surface)
        {
            if(!test&&localRefill!=null&&FactionIdentity.IsAlignedSuperpower(localPower))
                refilled[surface]+=PreferLocal(board,surface,localPower,localRefill,tally,original,removed);
        }
        LocalShare(NativeTwBoardSurface.Ship);
        LocalShare(NativeTwBoardSurface.Lounge);
        // D13 (docs/v2/MISSION-FAMILY-REVIEW-1220.md): the concourse terminal's family mix, swaps only (the surface keeps its size). Normal boards only.
        if(mix is not null&&!test&&!NativeOnFootBoardMix.Suspended)
        {
            var (mixed,refillVictims)=GroundMix(board,tally,enabled,mix,inSystemShare,original,removed);
            if(mixed>0)
            {
                refilled[NativeTwBoardSurface.OnFoot]+=mixed-refillVictims;
                OfflineDiagnostics.Current?.Write("info","missions","diversity.groundmix","Concourse offers above their family's official share were swapped for families below it (D13).",
                    new Dictionary<string,string?>{["swapped"]=mixed.ToString(CultureInfo.InvariantCulture)});
            }
        }
        // Keep the ground family mix and let the final hotspot pass add its independent offers.
        LocalShare(NativeTwBoardSurface.OnFoot);
        // D14 (docs/v2/MINING-MISSION-HOTSPOTS-1220.md): last, the mining hotspots add offers (never swap): a hot giver's extra mining offers from their own
        // streams, every rule checked, at most NativeMiningHotspots.MaximumBoardOffers and never above its share of the ship surface. Normal boards only.
        if(hotspot is not null&&!test&&!NativeMiningHotspots.Suspended)
        {
            const NativeTwBoardSurface surface=NativeTwBoardSurface.Ship;
            var families=enabled.Where(family=>NativeMiningHotspots.Extends(family)&&NativeTwBoards.SurfaceOf(family)==surface).ToArray();
            var size=board.Offers.Count(offer=>SurfaceOf(offer)==surface);
            var mining=board.Offers.Count(offer=>SurfaceOf(offer)==surface&&NativeMissionFamilies.Find(offer.Family) is {} family&&Group(family)=="S-MINE");
            // (mining + e) <= share x (size + e): the extras that keep the share.
            var room=(int)Math.Floor((NativeMiningHotspots.ShareCap*size-mining)/(1-NativeMiningHotspots.ShareCap));
            var count=Math.Min(NativeMiningHotspots.MaximumBoardOffers,room);
            if(families.Length>0&&count>0)
            {
                var accepted=0;
                var added=hotspot(surface,families,count,offer=>
                {
                    if(tally.Check(offer)!=NativeDiversityRule.None)return false;
                    // Refill may not have found enough valid replacements. Check the post-add share
                    // against the actual surface size, not the number of candidates before shaping.
                    if(tally.GiverRule(surface)&&Tally.CountsForGiver(offer)&&
                        tally.GiverCount(surface,offer.GiverFaction)+1>tally.GiverCap(surface,size+accepted+1))return false;
                    tally.Add(offer);accepted++;return true;
                });
                if(added>0)
                {
                    refilled[surface]+=added;
                    OfflineDiagnostics.Current?.Write("info","missions","diversity.hotspot","Hot givers added mining offers to the board (D14).",
                        new Dictionary<string,string?>{["added"]=added.ToString(CultureInfo.InvariantCulture),["mining"]=mining.ToString(CultureInfo.InvariantCulture),
                            ["size"]=size.ToString(CultureInfo.InvariantCulture)});
                }
            }
        }
        var counts=new Dictionary<NativeTwBoardSurface,(int,int)>();
        foreach(var surface in surfaces)counts[surface]=(before[surface],board.Offers.Count(offer=>SurfaceOf(offer)==surface));
        var byRule=removed.Where(item=>!back.Contains(item.Offer)).GroupBy(item=>item.Rule).ToDictionary(group=>group.Key,group=>group.Count());
        if(removed.Count>0)
        {
            var fields=new Dictionary<string,string?>{["removed"]=byRule.Values.Sum().ToString(CultureInfo.InvariantCulture),["testMode"]=test.ToString()};
            foreach(var (rule,count) in byRule.OrderBy(pair=>pair.Key))fields["rule."+rule]=count.ToString(CultureInfo.InvariantCulture);
            foreach(var surface in surfaces)
                fields[surface.ToString().ToLowerInvariant()]=before[surface].ToString(CultureInfo.InvariantCulture)+"->"+counts[surface].Item2.ToString(CultureInfo.InvariantCulture)
                    +" (+"+refilled[surface].ToString(CultureInfo.InvariantCulture)+")";
            OfflineDiagnostics.Current?.Write("info","missions","diversity.shaped","A mission board was shaped for variety (docs/MISSION-LOGIC-SPEC.md slice 1).",fields);
        }
        return new(byRule,refilled,restored,counts);
    }
    /// <summary>Try to source two thirds of each surface from the controlling superpower. Replace ordinary
    /// jobs only with valid draws of the same family. Never edit a giver, shrink a board or erase a faction.</summary>
    private static int PreferLocal(NativeMissionBoard board,NativeTwBoardSurface surface,ulong power,Refill refill,Tally tally,
        List<NativeMissionOffer> original,List<(NativeMissionOffer Offer,int Index,NativeDiversityRule Rule)> removed)
    {
        var rows=board.Offers.Where(o=>SurfaceOf(o)==surface).ToList();
        var missing=(2*rows.Count+2)/3-rows.Count(o=>o.GiverSuperpower==power);
        if(missing<=0)return 0;
        var counts=rows.GroupBy(o=>o.GiverFaction).ToDictionary(g=>g.Key,g=>g.Count());
        var cap=tally.GiverCap(surface,rows.Count);
        var replaced=0;
        // Spend slots of the largest non-local employers first, with their latest draws leaving first.
        var candidates=rows.Where(o=>o.GiverSuperpower!=power).Reverse().GroupBy(o=>o.GiverFaction)
            .SelectMany(g=>g.Select((o,i)=>(Offer:o,Remaining:counts[g.Key]-i))).OrderByDescending(x=>x.Remaining);
        foreach(var (old,_) in candidates)
        {
            if(missing==0)break;
            if(counts[old.GiverFaction]<=1||NativeMissionFamilies.Find(old.Family) is not {} family||
                Exempt(old,family)||Stack(old)||NativePowerContracts.Member(family)||old.Intervention!=null||
                old.PromotionNavy!=null||old.ConflictType!=null||Group(family)=="S-WAR")continue;
            var index=board.Offers.IndexOf(old);
            board.Offers.RemoveAt(index);tally.Remove(old);
            var put=refill(surface,[family],1,offer=>
            {
                if(offer.Family!=old.Family||offer.GiverSuperpower!=power||counts.GetValueOrDefault(offer.GiverFaction)>=cap||
                    InSystem(offer)&&!InSystem(old)||tally.Check(offer)!=NativeDiversityRule.None)return false;
                tally.Add(offer);
                counts[offer.GiverFaction]=counts.GetValueOrDefault(offer.GiverFaction)+1;
                return true;
            });
            if(put==0){board.Offers.Insert(index,old);tally.Add(old);continue;}
            counts[old.GiverFaction]--;missing--;
            var at=original.IndexOf(old);
            if(at>=0){removed.Add((old,at,NativeDiversityRule.LocalPower));replaced++;}
        }
        return replaced;
    }

    /// <summary>POLICY: the most leaving offers D13 tries for one family below its target on one board (each try is one refill draw).</summary>
    private const int MixTries=8;
    /// <summary>
    /// D13, the concourse terminal's family mix (docs/v2/MISSION-FAMILY-REVIEW-1220.md; weights <see cref="NativeOnFootBoardMix"/>). Each enabled ground
    /// family inside the quotas has a target count: its weight's share of the ground surface as it stands. The family furthest below its target takes
    /// the place of an offer of a family above its target, when that lowers the summed distance to the targets; the newcomer is drawn through the refill
    /// (its own stream; every rule checked, D12's in-system share never pushed above where it stands). The leaving offer goes first, so its settlement is
    /// free for the newcomer (one mission per settlement); when the family below offers nothing that passes, the leaving offer comes back to its place and
    /// the next one is tried (at most <see cref="MixTries"/>), then that family is not asked again on this board. So the surface keeps its size, a
    /// neighbourhood without settlements keeps the offers it has, and every swap moves the mix toward the official one.
    /// No board draw: the newcomers come from the families' refill streams. Returns the swaps and how many leaving offers were themselves refills.
    /// </summary>
    private static (int Swaps,int RefillVictims) GroundMix(NativeMissionBoard board,Tally tally,IReadOnlyList<NativeMissionFamily> enabled,Refill refill,int inSystemShare,
        List<NativeMissionOffer> original,List<(NativeMissionOffer Offer,int Index,NativeDiversityRule Rule)> removed)
    {
        const NativeTwBoardSurface surface=NativeTwBoardSurface.OnFoot;
        var families=enabled.Where(family=>NativeTwBoards.SurfaceOf(family)==surface&&!family.NpcGiver&&Group(family)!=Outside).ToArray();
        if(families.Length<2)return (0,0);
        bool Counted(NativeMissionOffer offer)=>NativeMissionFamilies.Find(offer.Family) is {} family&&NativeTwBoards.SurfaceOf(family)==surface&&!Exempt(offer,family);
        var size=board.Offers.Count(Counted);
        if(size<2)return (0,0);
        var weights=families.ToDictionary(family=>family.Key,NativeOnFootBoardMix.Weight,StringComparer.Ordinal);
        var total=weights.Values.Sum();
        var order=families.Select((family,index)=>(family.Key,index)).ToDictionary(item=>item.Key,item=>item.index,StringComparer.Ordinal);
        double Gap(NativeMissionFamily family)=>weights[family.Key]/total*size-board.Offers.Count(offer=>offer.Family==family.Key&&Counted(offer));
        // D12's bound on this surface (all its offers, as D12 counts them): a swap never raises the in-system count above max(bound, count now).
        var all=board.Offers.Count(offer=>SurfaceOf(offer)==surface);
        var bound=inSystemShare is >=0 and <100?(int)Math.Floor(inSystemShare*all/100.0):int.MaxValue;
        var generated=new HashSet<NativeMissionOffer>(original,ReferenceEqualityComparer.Instance);
        var exhausted=new HashSet<string>(StringComparer.Ordinal);
        var swaps=0;var refillVictims=0;
        for(var step=0;step<2*size;step++)
        {
            var under=families.Where(family=>!exhausted.Contains(family.Key)).Select(family=>(Family:family,Gap:Gap(family))).Where(item=>item.Gap>0)
                .OrderByDescending(item=>item.Gap).ThenBy(item=>order[item.Family.Key]).FirstOrDefault();
            if(under.Family is null)break;
            // One offer moved from a family above to the one below changes their distances to the targets by Gain each (1 for a gap of a whole offer
            // or more, 2 x gap - 1 below that): a swap is made only when the sum falls. The families above in that order: largest gap first.
            var overs=families.Select(family=>(Family:family,Gap:-Gap(family))).Where(item=>item.Gap>0&&item.Family.Key!=under.Family.Key&&Gain(item.Gap)+Gain(under.Gap)>0)
                .OrderByDescending(item=>item.Gap).ThenBy(item=>order[item.Family.Key]).Select(item=>item.Family.Key).ToList();
            if(overs.Count==0)break;
            // The leaving offers tried, latest first within each family above. A family below that needs a settlement tries those that hold one first, one
            // per settlement (the leaving offer frees it: where settlements are scarce, none other may be free, and only some fit the family's settlement
            // rule, e.g. an Anarchy-owned one for a legal kill).
            var candidates=overs.SelectMany(key=>board.Offers.Where(offer=>offer.Family==key&&Counted(offer)&&!Untouchable(offer)).Reverse()).ToList();
            if(under.Family.HoldsDestination)
            {
                var freed=new HashSet<ulong>();
                candidates=candidates.Where(offer=>NativeMissionContext.HoldsSettlement(offer)&&freed.Add(offer.DestinationMarket))
                    .Concat(candidates.Where(offer=>!NativeMissionContext.HoldsSettlement(offer)).Take(1)).ToList();
            }
            var placed=false;
            foreach(var victim in candidates.Take(MixTries))
            {
                var victimIndex=board.Offers.IndexOf(victim);
                var insideBefore=board.Offers.Count(offer=>SurfaceOf(offer)==surface&&InSystem(offer));
                board.Offers.RemoveAt(victimIndex);tally.Remove(victim);
                var insideAfter=insideBefore-(InSystem(victim)?1:0);
                if(refill(surface,[under.Family],1,offer=>
                {
                    if(offer.Family!=under.Family.Key||InSystem(offer)&&insideAfter+1>Math.Max(bound,insideBefore)||tally.Check(offer)!=NativeDiversityRule.None)return false;
                    tally.Add(offer);return true;
                })>0)
                {
                    swaps++;placed=true;
                    if(generated.Contains(victim))removed.Add((victim,original.FindIndex(value=>ReferenceEquals(value,victim)),NativeDiversityRule.GroundMix));else refillVictims++;
                    break;
                }
                board.Offers.Insert(victimIndex,victim);tally.Add(victim);
            }
            if(!placed)exhausted.Add(under.Family.Key);
        }
        return (swaps,refillVictims);
        static double Gain(double gap)=>gap>=1?1:2*gap-1;
    }
    private static NativeTwBoardSurface? SurfaceOf(NativeMissionOffer offer)=>NativeMissionFamilies.Find(offer.Family) is {} family?NativeTwBoards.SurfaceOf(family):null;
}
