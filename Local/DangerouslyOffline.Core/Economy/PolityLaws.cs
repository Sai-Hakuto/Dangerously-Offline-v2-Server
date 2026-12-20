using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// polity.laws.crimes of the starsystem document. Measured on 124 distinct official documents (557 polities, private 334925
/// captures): every polity carries the same 45 crimes in one fixed order, each {fine, bounty} plus fineModifier (0.25 for
/// illegalCommodities, 0.5 for stolen and the on-foot carrying crimes) whenever the fine is the per-unit 1, and the table is a pure
/// function of the polity's (allegiance, government) — one table per pair across every capture. Anarchy is the all-zero table.
/// Pairs never observed use the table shared by independent corporate/engineer/megaconstruction/prison (local fallback).
/// An empty crimes object (the earlier offline output) reads as a lawless jurisdiction.
/// </summary>
public static class PolityLaws
{
    private static readonly string[] CrimeNames=["assault","murder","piracy","stolen","illegalCommodities","disobeyPolice","fireInNoFireZone","fireInStation","dumpingDangerous","dumpingNearStation","dockingMinorBlockingAirlock","dockingMajorBlockingAirlock","dockingMinorBlockingLandingPad","dockingMajorBlockingLandingPad","dockingMinorTresspass","dockingMajorTresspass","interdiction","collidedAtSpeedInNoFireZone","collidedAtSpeedInNoFireZone_hulldamage","passengerWanted","recklessWeaponsDischarge","onFoot_murder","onFoot_assault","onFoot_damagingDefences","onFoot_trespass","onFoot_breakingAndEntering","onFoot_theft","onFoot_detectionOfWeapon","onFoot_failureToSubmitToPolice","onFoot_recklessEndangerment","onFoot_carryingIllegalGoods","onFoot_carryingStolenGoods","onFoot_carryingIllegalData","onFoot_propertyTheft","onFoot_identityTheft","onFoot_eBreachUse","onFoot_arcCutterUse","onFoot_overchargedPort","onFoot_overchargeIntent","onFoot_profileCloningIntent","onFoot_murderCommander","shuttleDestruction","onFoot_dataTransfer","stationTamperingMinor","stationTamperingMajor"];
    // fine/bounty per CrimeNames entry, from the official documents (keys: allegiance|government observed with that table).
    private static readonly Dictionary<string,string> CrimeTables=new(StringComparer.Ordinal)
    {
        ["alliance|confederacy"]="0/200 0/5000 0/300 1/0 1/0 150/0 50/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 100/0 200/0 0/150 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["alliance|corporate"]="0/200 0/5000 0/300 1/0 1/0 300/0 150/0 0/150 250/0 250/0 400/0 0/500 400/0 0/500 400/0 0/500 300/0 100/0 200/0 0/200 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["alliance|feudal"]="0/200 0/5000 0/300 1/0 1/0 150/0 50/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 100/0 200/0 0/200 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["alliance|patronage"]="0/200 0/5000 0/300 1/0 1/0 150/0 100/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 100/0 200/0 0/150 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["empire|dictatorship"]="0/300 0/5000 0/400 1/0 1/0 300/0 500/0 0/300 450/0 450/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 150/0 300/0 0/300 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["federation|confederacy"]="0/100 0/5000 0/100 1/0 1/0 50/0 50/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 50/0 100/0 0/150 100/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["federation|corporate"]="0/400 0/5000 0/600 1/0 1/0 150/0 100/0 0/100 250/0 250/0 400/0 0/500 400/0 0/500 400/0 0/500 300/0 200/0 400/0 0/300 400/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["empire|patronage"]="0/200 0/5000 0/300 1/0 1/0 150/0 100/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 300/0 100/0 200/0 0/200 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["federation|democracy"]="0/200 0/5000 0/300 1/0 1/0 150/0 100/0 0/100 150/0 150/0 400/0 0/600 400/0 0/600 400/0 0/600 300/0 100/0 200/0 0/200 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|anarchy"]="0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0",
        ["independent|carrier"]="0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/100 250/0 250/0 500/0 0/500 500/0 0/500 500/0 0/500 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0 0/0",
        ["independent|cooperative"]="0/100 0/5000 0/300 1/0 1/0 100/0 50/0 0/100 150/0 150/0 300/0 0/500 300/0 0/500 300/0 0/500 200/0 50/0 100/0 0/100 100/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|corporate"]="0/300 0/5000 0/400 1/0 1/0 150/0 100/0 0/100 250/0 250/0 500/0 0/500 500/0 0/500 500/0 0/500 200/0 150/0 300/0 0/150 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|engineer"]="0/300 0/5000 0/400 1/0 1/0 150/0 100/0 0/100 250/0 250/0 500/0 0/500 500/0 0/500 500/0 0/500 200/0 150/0 300/0 0/150 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|megaconstruction"]="0/300 0/5000 0/400 1/0 1/0 150/0 100/0 0/100 250/0 250/0 500/0 0/500 500/0 0/500 500/0 0/500 200/0 150/0 300/0 0/150 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|prison"]="0/300 0/5000 0/400 1/0 1/0 150/0 100/0 0/100 250/0 250/0 500/0 0/500 500/0 0/500 500/0 0/500 200/0 150/0 300/0 0/150 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|democracy"]="0/100 0/5000 0/150 1/0 1/0 100/0 50/0 0/100 150/0 150/0 200/0 0/400 200/0 0/400 200/0 0/400 100/0 50/0 100/0 0/100 100/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|dictatorship"]="0/300 0/5000 0/400 1/0 1/0 250/0 200/0 0/300 250/0 250/0 500/0 0/1000 500/0 0/1000 500/0 0/1000 200/0 150/0 300/0 0/150 300/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|feudal"]="0/100 0/5000 0/150 1/0 1/0 100/0 50/0 0/100 150/0 150/0 300/0 0/500 300/0 0/500 300/0 0/500 100/0 50/0 100/0 0/100 100/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["independent|prisoncolony"]="0/100 0/5000 0/150 1/0 1/0 200/0 100/0 0/100 250/0 250/0 400/0 0/600 400/0 0/600 400/0 0/600 200/0 50/0 100/0 0/100 100/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/60000 500/0 1000/0 1000/0",
        ["pilotsfederation|democracy"]="0/200 0/10000 0/300 1/0 1/0 150/0 100/0 0/100 400/0 400/0 200/0 0/400 200/0 0/400 200/0 0/400 200/0 100/0 100/0 0/150 200/0 0/1000 0/500 100/0 250/0 250/0 500/0 250/0 500/0 250/0 1/0 1/0 1/0 500/0 500/0 250/0 250/0 250/0 250/0 250/0 0/2000 0/120000 500/0 1000/0 1000/0",
    };
    private const string FallbackKey="independent|corporate";
    private const string AnarchyKey="independent|anarchy";
    private const string CarrierKey="independent|carrier";

    /// <summary>The fine/bounty row for a polity, keyed by its allegiance and government codes.</summary>
    internal static string Table(string allegiance,string government)
    {
        if(government=="anarchy")return CrimeTables[AnarchyKey];
        if(government=="carrier")return CrimeTables[CarrierKey];
        return CrimeTables.TryGetValue(allegiance+"|"+government,out var row)?row:CrimeTables[FallbackKey];
    }

    /// <summary>Writes the "crimes" object (inside "laws") for a polity.</summary>
    public static void WriteCrimes(Utf8JsonWriter writer,string allegiance,string government)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var row=Table(allegiance,government).Split(' ');
        writer.WriteStartObject("crimes");
        for(var i=0;i<CrimeNames.Length;i++)
        {
            var slash=row[i].IndexOf('/',StringComparison.Ordinal);
            var fine=int.Parse(row[i].AsSpan(0,slash),CultureInfo.InvariantCulture);var bounty=int.Parse(row[i].AsSpan(slash+1),CultureInfo.InvariantCulture);
            writer.WriteStartObject(CrimeNames[i]);
            writer.WriteNumber("fine",fine);writer.WriteNumber("bounty",bounty);
            if(fine==1)writer.WriteNumber("fineModifier",CrimeNames[i]=="illegalCommodities"?0.25:0.5);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
