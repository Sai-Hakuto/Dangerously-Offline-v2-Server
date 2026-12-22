using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The shadow broker's contract (docs/SHADOW-BROKER-SPEC.md section 10, slice 1): template 79935 <c>Mission_AltruismCredits</c>, charged at the giver in one RPC87, that also hands over
/// ship materials in the same commit. Offered only at a Black Market station, and only when the key <see cref="NativeShadowBrokerPolicy.FamilyKey"/> is named in EDO_MISSION_OPTIN
/// (never through "all": <see cref="ExplicitOptIn"/>).
/// <para>EVIDENCE: the donation's objectives, results and charge (8 captured end to end, <see cref="NativeDonationFamily"/>); RPC87 S50 and S38 of a ship-material hand-in (3 official).
/// INFERRED: the two together on this template, which is why the family is <see cref="InferredFrom"/> and why the two open questions are switches (<see cref="NativeShadowBrokerSettings"/>).</para>
/// <para>Not a subclass of <see cref="NativeDonationFamily"/>: the Powerplay merits and the private replay test for that type, and a broker contract is neither.</para>
/// </summary>
internal sealed class NativeShadowBrokerFamily:NativeMissionFamily
{
    internal const int Pass=26;
    public override string Key=>NativeShadowBrokerPolicy.FamilyKey;
    public override string Template=>"Mission_AltruismCredits";
    public override ulong TemplateId=>79935;
    public override uint Category=>42;
    public override string ShortName=>"AltruismCredits";
    public override string? InferredFrom=>"AltruismCredits";
    public override int BoardPass=>Pass;
    public override bool ExplicitOptIn=>true;
    public override bool PaidService=>true;
    public override bool EngineerInvite=>false;
    /// <summary>The donation's own value: a contract that grants nothing.</summary>
    public override byte TurnInU70=>3;
    /// <summary>LIVE-TEST QUESTION 1 (<see cref="NativeShadowBrokerSettings.TurnInU70"/>): official material hand-ins answer 1, donations 3, and no capture holds both.</summary>
    public override byte MaterialTurnInU70=>NativeShadowBrokerSettings.Current.TurnInU70;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.GiverStation,1,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,2,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
    ];

    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(ordinal>=NativeShadowBrokerPolicy.MaterialGivers||context.Economy?.Market(context.Market)?.HasBlackMarket!=true)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        if(NativeShadowBrokerPolicy.Pick(context.Broker,context.Now,Draw) is not {} pick)yield break;
        var price=NativeShadowBrokerPolicy.Price(pick.Tier,pick.Quantity);
        yield return new()
        {
            Family=Key,Expiry=context.Now+NativeShadowBrokerPolicy.OfferSeconds,BaseReward=price,
            Options=[new(){Credits=-price,Boost=NativeMissionRewards.MaterialBoost,Microresource=pick.Material,MicroresourceQuantity=pick.Quantity}],
        };
        // The identity contract (docs/SHADOW-BROKER-SPEC.md 5.1, behind EDO_SHADOW_IDENTITY): the first giver only, and not while it could not be bought. The same donation, no material.
        if(ordinal==0&&NativeShadowBroker.Unavailable(context.Broker,context.BrokerPlayed) is null)
            yield return new(){Family=Key,Expiry=context.Now+NativeShadowBrokerPolicy.OfferSeconds,BaseReward=NativeShadowBroker.IdentityPrice,Options=[new(){Credits=-NativeShadowBroker.IdentityPrice}]};
    }
    /// <summary>Test mode: the expiry only (the price table is the formula).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context){TestExpiry(offer,settings,context);return true;}

    private static EdServerMissionParam Donate(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_REWARD_DONATE;",F6(-offer.BaseReward),3,1);
    /// <summary>LIVE-TEST QUESTION 2 (<see cref="NativeShadowBrokerSettings.Records"/>): records 42/48 next to the DONATE record have never been seen. Off by default; on, they come first, as on every official material option.</summary>
    private static IEnumerable<EdServerMissionParam> Material(NativeMissionOffer offer)=>
        NativeShadowBrokerSettings.Current.Records?NativeOnFootRewards.Records(offer.Options[0],1):[];
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..Material(offer),Donate(offer),TimeLeft(offer.Expiry),
        new("$MissionUtil_Reputation_Effect;",F6(0),34,1),new("$MissionUtil_Influence_Effect;",F6(0),35,1),
        new("","Mission_AltruismCredits_Tip",40,0),
    ];
    public override string Variables(NativeMissionOffer offer)=>$":#Donation={F6(offer.BaseReward)}{Contact(offer)}";
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            EdServerMissionObjectiveCodec.Timeout=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1),
            EdServerMissionObjectiveCodec.Panel=>EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=Template,Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    ..Material(offer),Donate(offer),GoToStation(offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
                    new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                    new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                    TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                ],
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,Flags=BigInteger.Zero,ShortName=ShortName,
            }),
            _=>EdServerMissionObjectiveCodec.WriteVisitStation(new()
            {
                Template=Template,Params=[..Material(offer),Donate(offer),TimeLeft(offer.Expiry)],Kind=3,Category=Category,StationFaction=offer.GiverFaction,
                ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
            }),
        };
    }
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)option.Credits;
    /// <summary>The price less the credit equivalent of the units that do not fit the material stack (<see cref="Overflow"/>), in the hand-in's own creditDelta.</summary>
    public override long TurnInCredits(NativeCommanderSave save,NativeMission mission,NativeMissionOption option,long now,AccountState? account=null)=>
        (long)option.Credits+(Overflow(save,option,account) is {} overflow?overflow.Refund:0);

    /// <summary>
    /// What a material hand-in delivers against the stack held before it (docs/SHADOW-BROKER-SPEC.md 5.6 and 9, owner decision 2026-11-18: what does not fit
    /// is paid in credits). POLICY: the units are the delivered round(offered x 1.075); each unit that does not fit is worth the price per delivered unit, so
    /// the refund is floor(price x converted / delivered), exactly the price when nothing fits and never more (the creditDelta stays a charge, never income).
    /// Null for the identity contract and an uncatalogued material (no material, no refund).
    /// </summary>
    internal static (int Delivered,int Given,int Converted,long Refund)? Overflow(NativeCommanderSave save,NativeMissionOption option,AccountState? account=null)
    {
        if(option.Microresource.Length==0||option.MicroresourceQuantity<1||option.Credits>=0)return null;
        var stack=NativeMicroresourceServices.Rows(save.Materials,BundledData.NativeMaterials).FirstOrDefault(row=>row.Name.Equals(option.Microresource,StringComparison.OrdinalIgnoreCase));
        if(stack is null)return null;
        var delivered=NativeMissionServices.RewardQuantity(option.MicroresourceQuantity,account);
        var given=Math.Clamp(stack.Capacity-stack.Quantity,0,delivered);
        return (delivered,given,delivered-given,Refund((long)-option.Credits,delivered,delivered-given));
    }
    /// <summary>floor(price x converted / delivered): strictly increasing in <paramref name="converted"/> (the price is far above the 13-unit pack), so <see cref="Settled"/> reads the units back.</summary>
    private static long Refund(long price,int delivered,int converted)=>
        converted<=0?0:converted>=delivered?price:(long)(new BigInteger(price)*converted/delivered);
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    /// <summary>No "influence up" line for a payment: the summary is left out, as the on-foot and passenger results do.</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
    /// <summary>A broker contract left unpaid costs no standing.</summary>
    public override double PenaltyNominal(NativeMission mission)=>0;

    /// <summary>Refused at accept (the commander sees MissionNotAvailable) when the contract would pass the weekly limit, counting the contracts already held.</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        var option=mission.Offer.Options[0];
        if(option.Microresource.Length==0)return NativeShadowBroker.Unavailable(account.NativeShadowBroker,NativeNotoriety.Played(account)) is null
            &&!ledger.Active.Any(value=>value.Offer.Family==Key&&value.Offer.Options[0].Microresource.Length==0)?null:"MissionNotAvailable";
        var held=ledger.Active.Where(value=>value.Offer.Family==Key).SelectMany(value=>value.Offer.Options).Where(value=>NativeShadowBrokerPolicy.TierOf(value.Microresource)==NativeShadowBrokerPolicy.TierOf(option.Microresource)).Sum(value=>value.MicroresourceQuantity);
        return NativeShadowBrokerPolicy.WithinLimit(account.NativeShadowBroker,option.Microresource,option.MicroresourceQuantity+held,now)?null:"MissionNotAvailable";
    }
    /// <summary>Never charged for nothing: every reason the hand-in could not deliver what it charges for is refused here, before the debit (RPC86, the mission stays).
    /// A full stack is not such a reason: the units that do not fit are paid back in the same creditDelta (<see cref="Overflow"/>).</summary>
    public override string? TurnInBlocked(AccountState account,NativeMission mission,long now)
    {
        var option=mission.Offer.Options[0];
        if(option.Microresource.Length==0)return NativeShadowBroker.Unavailable(account.NativeShadowBroker,NativeNotoriety.Played(account));
        var save=NativeStationModel.Current(account);
        var rows=NativeMicroresourceServices.Rows(save.Materials,BundledData.NativeMaterials);
        var stack=rows.FirstOrDefault(row=>row.Name.Equals(option.Microresource,StringComparison.OrdinalIgnoreCase));
        if(stack is null)return "uncatalogued";
        // The weekly limit counts the units this hand-in would give (as Settled records them): a full stack completes for net 0, never refused for the week.
        var given=Math.Min(Overflow(save,option,account)?.Given??option.MicroresourceQuantity,option.MicroresourceQuantity);
        if(given>0&&!NativeShadowBrokerPolicy.WithinLimit(account.NativeShadowBroker,option.Microresource,given,now))return "weekly-limit";
        return null;
    }
    public override void TurnInRefused(AccountState account,NativeMission mission)
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var save=NativeStationModel.Current(account);var offer=mission.Offer; // this clock is for the log line only
        var atGiver=NativeBank.DockedMarket(account)==offer.GiverMarket&&(save.Profile.CurrentSystem&FactionIdentity.SystemMask)==(offer.GiverSystem&FactionIdentity.SystemMask);
        var charge=Math.Abs(NativeProfileImport.Mission(account,TurnInCredits(save,mission,offer.Options[0],now,account)).Credited);
        var reason=offer.Expiry<=now?"expired":!atGiver?"not-docked-at-giver":TurnInBlocked(account,mission,now)??(save.Snapshot.Credits<charge?"credits":"other");
        OfflineDiagnostics.Current?.Write("info","missions","shadow.handin.refused","A broker hand-in was refused; the mission stays and nothing was charged.",
            new Dictionary<string,string?>{["reason"]=reason,["tier"]=NativeShadowBrokerPolicy.TierOf(offer.Options[0].Microresource).ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>One log line per live-test question of the spec's section 11, then the purchase is counted, in the hand-in's own transaction.</summary>
    public override void Settled(AccountState account,NativeMission mission,NativeMissionOption option,long credits,long moved,long now)
    {
        OfflineDiagnostics.Current?.Write("info","missions","shadow.question.redock","LIVE-TEST: how long after accepting the broker contract the hand-in arrived (a few seconds means no redock was needed).",
            new Dictionary<string,string?>{["secondsAfterAccept"]=(now-mission.Accepted).ToString(CultureInfo.InvariantCulture)});
        OfflineDiagnostics.Current?.Write("info","missions","shadow.question.charge","LIVE-TEST: the broker's base price against what the balance moved (the squadron perk question).",
            new Dictionary<string,string?>{["basePrice"]=Math.Abs(credits).ToString(CultureInfo.InvariantCulture),["balanceMoved"]=moved.ToString(CultureInfo.InvariantCulture)});
        if(option.Microresource.Length>0)
        {
            // The units back from the refund this hand-in paid (Refund is strictly increasing); the stack has already been credited, so it is not re-read.
            var refund=credits-(long)option.Credits;var delivered=NativeMissionServices.RewardQuantity(option.MicroresourceQuantity,account);var price=(long)-option.Credits;
            var converted=refund<=0?0:Enumerable.Range(1,delivered).FirstOrDefault(units=>Refund(price,delivered,units)==refund);
            var given=delivered-converted;
            if(converted>0)
                OfflineDiagnostics.Current?.Write("info","missions","shadow.handin.overflow","A broker hand-in did not fit the material stack; the rest was paid back in the hand-in's credits.",
                    new Dictionary<string,string?>{["tier"]=NativeShadowBrokerPolicy.TierOf(option.Microresource).ToString(CultureInfo.InvariantCulture),
                        ["unitsGiven"]=given.ToString(CultureInfo.InvariantCulture),["unitsConverted"]=converted.ToString(CultureInfo.InvariantCulture),
                        ["credits"]=refund.ToString(CultureInfo.InvariantCulture),["creditDelta"]=credits.ToString(CultureInfo.InvariantCulture)});
            OfflineDiagnostics.Current?.Write("info","missions","shadow.question.grant","LIVE-TEST: what the hand-in answers; compare the material count in the client (S50 and S38 on this template).",
                new Dictionary<string,string?>{["u70"]=MaterialTurnInU70.ToString(CultureInfo.InvariantCulture),["s50"]=$"{option.Microresource},{option.MicroresourceQuantity};",
                    ["expectedGain"]=NativeMissionServices.RewardQuantity(option.MicroresourceQuantity,account).ToString(CultureInfo.InvariantCulture),
                    ["records"]=NativeShadowBrokerSettings.Current.Records?"on":"off"});
            // The weekly limit counts the units given as material (never more than offered); nothing given, nothing counted.
            if(Math.Min(given,option.MicroresourceQuantity) is var counted and >0)NativeShadowBrokerPolicy.Bought(account,option.Microresource,counted,now);
        }
        else NativeShadowBroker.Create(account,now);
    }
}

/// <summary>
/// The switches of the broker contract that one live attempt decides (setting EDO_SHADOW_BROKER, read once; absent: the values the spec's live test starts with).
/// </summary>
/// <param name="TurnInU70">u70 of a hand-in that grants a material (0..4; official material hand-ins 1, donations 3). The spec's section 11 starts at 3 and goes to 1 if the charge arrives but no material.</param>
/// <param name="Records">Whether the offer, the panel and the station objective carry the material records 42/48 (default off: without them the offer has the records of the captured donation, in its order, reputation and influence at zero,
/// so the first live attempt adds the least new risk; the board then reads as a plain donation and the material is named in the terminal tab; the grant is unaffected).</param>
internal sealed record NativeShadowBrokerSettings(byte TurnInU70=3,bool Records=false)
{
    internal const string Variable="EDO_SHADOW_BROKER";
    private static readonly Lazy<NativeShadowBrokerSettings> fromEnvironment=new(()=>Parse(Environment.GetEnvironmentVariable(Variable)));
    private static readonly AsyncLocal<NativeShadowBrokerSettings?> scoped=new();
    internal static NativeShadowBrokerSettings Current=>scoped.Value??fromEnvironment.Value;
    /// <summary>TEST SEAM: the settings of this execution flow until the scope is disposed.</summary>
    internal static IDisposable Scoped(NativeShadowBrokerSettings settings){var before=scoped.Value;scoped.Value=settings;return new Scope(before);}
    private sealed class Scope(NativeShadowBrokerSettings? before):IDisposable{public void Dispose()=>scoped.Value=before;}
    /// <summary>"u70=1,records=0": unknown tokens and out-of-range values are ignored and logged.</summary>
    internal static NativeShadowBrokerSettings Parse(string? text)=>Parse(text,true,out _);
    internal static bool ValidInput(string text)
    {
        Parse(text,false,out var valid);
        return valid;
    }
    private static NativeShadowBrokerSettings Parse(string? text,bool log,out bool valid)
    {
        var settings=new NativeShadowBrokerSettings();
        var tokens=(text??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        valid=tokens.Length>0;
        foreach(var token in tokens)
        {
            var pair=token.Split('=',2);
            if(pair is ["u70",var u70]&&byte.TryParse(u70,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value<=4)settings=settings with{TurnInU70=value};
            else if(pair is ["records","0" or "off" or "false"])settings=settings with{Records=false};
            else if(pair is ["records","1" or "on" or "true"])settings=settings with{Records=true};
            else
            {
                valid=false;
                if(log)OfflineDiagnostics.Current?.Write("warning","missions","shadow.settings.ignored","A token of the broker settings was ignored.",new Dictionary<string,string?>{["token"]=token.Length<=32?token:token[..32]});
            }
        }
        return settings;
    }
}
