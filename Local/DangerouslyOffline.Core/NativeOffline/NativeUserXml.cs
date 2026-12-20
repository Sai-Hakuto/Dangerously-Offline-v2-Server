using System.Text;
using System.Xml.Linq;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

internal static class NativeUserXml
{
    /// <summary>The nine content-mode capabilities every commander is served, in the order the user document and the session vector list them.</summary>
    private static readonly string[] OdysseyCapabilities =
    [
        "SHIP", "MULTICREW", "PLANETARY_LANDINGS", "LANDING_AIRLESS", "ALLOW_COMMS", "GATED_CONTENT", "LANDING_ATMOS_TENUOUS", "SPACE_LEGS", "OPERATIONS"
    ];
    internal static IReadOnlyList<string> Capabilities=>OdysseyCapabilities;

    /// <summary>
    /// The document of GET user: who the user is, the one commander, the content modes and the owned product SKUs. Names travel as the
    /// upper-case hex of their UTF-8 bytes. Contract: docs/contracts/core-data/NativeUserXml.md.
    /// </summary>
    internal static string Write(AccountState account, IReadOnlyCollection<string>? unlockSkus = null)
    {
        var user = account.NativeUserId;
        if (user == 0) throw new InvalidOperationException("The account has no private native identity yet.");
        var commander = account.Commander;
        var pilot = HexText(string.IsNullOrEmpty(commander.Name) ? account.DisplayName : commander.Name);
        var build = account.NativeSave?.Profile.GameVersion ?? new NativeSavegameGameVersion("Elite Dangerous: Odyssey", "4.4.1.1", 332841, 0);

        var owned = new XElement("sku");
        foreach (var sku in unlockSkus ?? [])
            owned.Add(new XElement("item", new XElement("name", sku), new XElement("count", 1)));

        var entry = new XElement("commander", new XElement("id", user), new XElement("name", pilot), new XElement("credits", commander.Credits));
        // Only a ship the commander really flies is named; an account without one gets no ship elements.
        if (commander.Ships.Find(static ship => ship.Active) is { } flown)
        {
            entry.Add(new XElement("currentShip", flown.Id));
            entry.Add(new XElement("parentShip", flown.Id));
        }

        var document = new XElement("data",
            owned,
            new XElement("capabilities", Array.ConvertAll(OdysseyCapabilities, static capability => new XElement("item", capability))),
            new XElement("gameVersion",
                new XElement("name", build.Name), new XElement("semver", build.Semver), new XElement("version", build.Version), new XElement("dev", build.Dev)),
            new XElement("user", new XElement("id", user), new XElement("commsID", user), new XElement("displayName", HexText(account.DisplayName))),
            new XElement("commanders", entry),
            new XElement("privategroups"),
            new XElement("starterpacks"),
            new XElement("lastCommanderName", pilot));
        return document.ToString(SaveOptions.DisableFormatting);
    }
    private static string HexText(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// The RPC14 player information of this commander (<see cref="EdServerPeerInfoMessageCodec.CreatePlayerInfoReply"/>): commander id
    /// (the cmdrId of the HTTP routes), the plain name, the current (or, on foot, parent) ship prototype, fingerprint 0, then the
    /// entitlement SKUs followed by <see cref="Capabilities"/> (official order: SKUs, then the nine mode capabilities). The same list keys the
    /// ServerAdmin override 98 (LocalReplicationApplication), so both carry one bounded vector (<see cref="SessionVector"/>).
    /// POLICY: like the user document, product SKUs only from the opt-in EDO_ENTITLEMENTS pack (listed first); the savegame serves no
    /// "fingerprint", so the client default 0 is used.
    /// Null without a private identity or a native save (the caller then keeps the unavailable reply).
    /// </summary>
    internal static NativeLocalPlayerInformation? Player(AccountState account,IReadOnlyCollection<string>? unlockSkus=null)
    {
        if(account.NativeUserId==0||account.NativeSave is not {} save)return null;
        var name=string.IsNullOrEmpty(account.Commander.Name)?account.DisplayName:account.Commander.Name;
        var vessels=save.Snapshot.Vessels;
        var ship=vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId)??vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.ParentVesselId);
        return new((ulong)account.NativeUserId,name,ship?.Name??"",0,SessionVector(name,ship?.Name??"",unlockSkus??[]));
    }
    /// <summary>
    /// The session entitlement vector (RPC14 and override 98): the SKUs in their given order while the RPC14 reply stays within its bounds
    /// (<see cref="EdServerPeerInfoMessageCodec.MaximumPlayerStrings"/> strings, <see cref="EdServerCallEnvelopeCodec.MaximumPayloadBits"/>
    /// payload bits), then the nine capabilities, which are never cut (SPACE_LEGS gates Disembark). A cut is logged; the full list stays in
    /// the user document. EVIDENCE: the official vector held 191-199 strings (RPC14 and override 98 alike).
    /// </summary>
    internal static IReadOnlyList<string> SessionVector(string commanderName,string shipName,IEnumerable<string> skus)
    {
        static int Bits(string text)=>32+8*Encoding.UTF8.GetByteCount(text);
        // method 8, request 32, commander 64, fingerprint 32, count exponent 5 + up to 9 remainder bits, then the strings.
        var budget=EdServerCallEnvelopeCodec.MaximumPayloadBits-(8+32+64+32+5+9)-Bits(commanderName)-Bits(shipName)-OdysseyCapabilities.Sum(Bits);
        var room=EdServerPeerInfoMessageCodec.MaximumPlayerStrings-OdysseyCapabilities.Length;
        var vector=new List<string>();var cut=0;
        foreach(var sku in skus)
        {
            var bits=Bits(sku);
            if(vector.Count<room&&bits<=budget){vector.Add(sku);budget-=bits;}else cut++;
        }
        if(cut>0)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.cosmetics","entitlements.session.bounded",
            "The session entitlement vector is full; later SKUs are listed only in the user document.",
            new Dictionary<string,string?>{["listed"]=vector.Count.ToString(),["cut"]=cut.ToString()});
        vector.AddRange(OdysseyCapabilities);return vector;
    }
}
