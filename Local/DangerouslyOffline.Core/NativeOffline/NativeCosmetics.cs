using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The cosmetics service's ownership core: ONE entitlement set per commander that every ownership report and every equip check reads
/// (COSMETICS.md, research cosmetics-334925.md section 6).
/// <para>Entitlements = private product SKUs (opt-in EDO_ENTITLEMENTS pack, <see cref="NativeProductEntitlements"/>; first, so the RPC14 bound
/// never drops them) ∪ technology broker unlock SKUs ∪ purchased store SKUs (<see cref="NativeArxLedger.Owned"/>: each order records the
/// module's purchase_sku and every itemslist sku, so a pack expands to its items) ∪ imported owned cosmetics (purchase and item skus; only
/// with EDO_STORE_IMPORTED_COSMETICS=1) ∪ default items (staged modules whose every item is a carrier default-loadout module) ∪ derived
/// packs (a staged module whose every item sku is entitled), minus the consumable ship-bundle skus; the nine user capabilities follow
/// (<see cref="NativeUserXml.Capabilities"/>, never in the sku table).</para>
/// Readers: GET commander/dlc and featured <c>owned</c> (NativeStoreServices), GET /2.0/elite/user &lt;sku&gt; (also with refresh=1),
/// the RPC13 self lookup's RPC14 vector and the ServerAdmin override-98 keys (<see cref="Player"/>, bounded by NativeUserXml.Player),
/// cosmetic fits (shipyard/modules/trade at unitPrice 0) and owner/livery.
/// <list type="bullet">
/// <item>EVIDENCE: the client sets a module owned at parse from dlc owned OR E(sku) (1E386A0) and on refresh from E(sku) only (1E458E0);
/// the official server listed a bought bundle's skus in the next session's RPC14 vector (full-20261031-123111 → full-20261101-000606).</item>
/// <item>INFERENCE: E is the user document's sku list (plus this session's order replies); a safe server writes all three carriers.</item>
/// <item>POLICY: price-0 modules are NOT owned until ordered (EVIDENCE: both captured official orders were free bundles, ordered explicitly);
/// a ship bundle is consumable (never owned, NativeStoreServices); the defaults rule covers the carrier default loadout only.</item>
/// </list>
/// Order (stable, any order is accepted: the official vector is neither sorted nor RPC14-ordered): product SKUs (pack order), unlocks,
/// purchases (ledger order), imported, defaults, derived packs. Distinct. The user document appends the carrier livery grant.
/// </summary>
internal sealed class NativeCosmetics(Func<string,NativeDataReply?> reference,Func<AccountState,IReadOnlyList<string>>? unlocks=null,bool importedCosmetics=false,
    IReadOnlyList<string>? products=null,IReadOnlyList<string>? carrierLivery=null)
{
    /// <summary>
    /// The carrier livery grant (production passes it; tests opt in): a commander who owns a fleet carrier owns every carrier cosmetic.
    /// <list type="bullet">
    /// <item>EVIDENCE (v41 paint probe, run offline-game-7808ffcd…): the client's own module SKU of paintjob_carrierdockb_salvageblue is
    /// FORC_FDEV_V_DRAKE_CARRIER_1021 and of paintjob_carrierdockb_tacticalblue FORC_FDEV_V_DRAKE_CARRIER_1006; neither was in the user
    /// document, so the live carrier module computed "not owned" (439D580 with the diagnostic buffer → 1, outcome layout-only) and the paint
    /// fell back to the default, while the preview container's override computed 0 (owned). Defaults carry ELITE_SPECIFIC_V_COMBAT_DECAL_1000.
    /// No staged store catalogue lists any FORC_FDEV_V_DRAKE_CARRIER_ SKU.</item>
    /// <item>POLICY: the family is granted as a range (1000-1299); the complete module list lives only in client game data. A SKU outside the
    /// range shows up in the paint probe as an ownership.compute row with diag=1 and own=1.</item>
    /// <item>User document only, listed last: the owner check (2656A20) reads the user document's sku set; the bounded session vector
    /// (RPC14/override 98) and the store owned flags do not carry the grant (300 strings would fill the vector and hide real cuts).</item>
    /// <item>EVIDENCE (v45 paint probe, run offline-game-2b39ce50…): the ATC voice module atcvoicepack_voxatc_fc_02 carries the client SKU
    /// FORC_FDEV_V_ATC_1001 and computed not owned (own=1); the voice family FORC_FDEV_V_ATC_1000-1099 is granted with the paints.</item>
    /// </list>
    /// </summary>
    internal static readonly IReadOnlyList<string> CarrierLiverySkus=
        [..Enumerable.Range(1000,300).Select(n=>$"FORC_FDEV_V_DRAKE_CARRIER_{n}"),..Enumerable.Range(1000,100).Select(n=>$"FORC_FDEV_V_ATC_{n}")];

    internal Func<string,NativeDataReply?> Reference=>reference;
    internal bool ImportedCosmetics=>importedCosmetics;
    private static readonly string[] Documents=[NativeStoreServices.Catalogue,NativeStoreServices.Featured,NativeStoreBundles.FeaturedBundles];

    /// <summary>The entitlement SKUs (no capabilities), distinct, in the stable order of the class summary.</summary>
    internal IReadOnlyList<string> Skus(AccountState account)
    {
        var indexes=Indexes();
        var result=new List<string>();var seen=new HashSet<string>(StringComparer.Ordinal);
        void Add(string sku,bool permanent=false)
        {
            if(NativeStoreServices.ValidSku(sku)&&(permanent||!indexes.Any(index=>index.Consumable.Contains(sku)))&&seen.Add(sku))result.Add(sku);
        }
        foreach(var sku in products??[])Add(sku);
        foreach(var sku in unlocks?.Invoke(account)??[])Add(sku);
        var permanentProducts=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
        foreach(var sku in account.NativeArx.Owned)
        {
            // 4.5 purchased product IDs survive redemption. Do not expose ship delivery
            // loadouts as owned cosmetics. The 4.4 catalogue retains its consumable rules.
            Add(sku,permanentProducts&&!sku.Contains("_LOADOUT_",StringComparison.Ordinal));
        }
        // A vehicle product sku implied by an owned store loadout (the Rhino: NativeLaunchbay.RhinoSku), right after the purchases.
        foreach(var sku in NativeLaunchbay.DerivedEntitlements(account.NativeArx.Owned))Add(sku);
        if(importedCosmetics&&account.NativeProfile.Cosmetics is {} imported)
            foreach(var module in imported.Modules)
            {
                NativeStoreServices.Offer offer;
                try{offer=NativeStoreServices.Offer.From(module);}catch(InvalidDataException){continue;}
                Add(offer.Sku);foreach(var item in offer.Items)Add(item);
            }
        foreach(var index in indexes)foreach(var sku in index.Defaults)Add(sku);
        foreach(var index in indexes)
            foreach(var (sku,items) in index.Packs)
                if(items.All(seen.Contains))Add(sku);
        return result;
    }
    /// <summary>The entitlement set (no capabilities) for membership checks.</summary>
    internal HashSet<string> Set(AccountState account)=>new(Skus(account),StringComparer.Ordinal);
    /// <summary>The full entitlement list: <see cref="Skus"/> then the nine user capabilities.</summary>
    internal IReadOnlyList<string> Entitlements(AccountState account)=>[..Skus(account),..NativeUserXml.Capabilities];
    /// <summary>GET /2.0/elite/user: the sku table lists every entitlement sku (the client's E).</summary>
    internal string UserDocument(AccountState account)=>NativeUserXml.Write(account,[..Skus(account),..CarrierLivery(account)]);
    /// <summary>The carrier livery grant of a carrier owner that is not already entitled; user document only (see <see cref="CarrierLiverySkus"/>).</summary>
    internal IEnumerable<string> CarrierLivery(AccountState account)
    {
        if(account.NativeFleetCarrier?.Owned.Any()!=true||carrierLivery is not {Count:>0} grant)return [];
        var set=Set(account);return grant.Where(sku=>!set.Contains(sku));
    }
    /// <summary>The RPC14 player information and the override-98 names (bounded session vector, see NativeUserXml.Player).</summary>
    internal NativeLocalPlayerInformation? Player(AccountState account)=>NativeUserXml.Player(account,Skus(account));
    /// <summary>True when any staged sku granting the item is entitled.</summary>
    internal bool Owns(AccountState account,NativeStoreServices.CosmeticItem item){var set=Set(account);return item.Skus.Any(set.Contains);}
    /// <summary>
    /// owner/livery: whether the commander owns the carrier module <paramref name="name"/>. Null when no staged store item lists it (the default
    /// loadout and the captured carrier catalogue have no store sku: nothing to own), else true when an entitled sku grants it.
    /// </summary>
    /// <remarks>A 337337 commander: the 4.5 store skus that grant the name (<see cref="LawAndDisorderSkus"/>) are read first and own it too, so a
    /// cosmetic only the 4.5 store sells is judged; a legacy commander reads the legacy documents only, as before.</remarks>
    internal bool? OwnsModule(AccountState account,string name)
    {
        if(NativeCarrierVendor.DefaultModule(name) is not null)return null;
        var v2=NativeContentBuild.LawAndDisorder(account)&&LawAndDisorderSkus?.Invoke(name) is {Count:>0} listed?listed:null;
        NativeStoreServices.CosmeticItem? item=null;
        if(NativeStoreServices.FindCosmeticByName(reference,name) is {} found&&found.Id is >0 and <=uint.MaxValue)item=NativeStoreServices.FindCosmetic(reference,(uint)found.Id);
        if(v2 is null)return item is null?null:Owns(account,item);
        // The 4.5 store sells carrier cosmetics (FORC_FDEV_V_DRAKE_CARRIER_*): judged against the user document's set, so a carrier owner keeps the
        // carrier livery grant (a legacy commander never reaches this: the legacy documents list no carrier sku, the answer stays null).
        var set=Set(account);set.UnionWith(CarrierLivery(account));
        return v2.Any(set.Contains)||item?.Skus.Any(set.Contains)==true;
    }
    /// <summary>The 4.5 store skus that grant a cosmetic item_name (NativeStore2Services.CosmeticSkus); null outside production wiring and tests.</summary>
    internal Func<string,IReadOnlyList<string>>? LawAndDisorderSkus{get;init;}
    /// <summary>A cheap monotonic fingerprint of the entitlement sources a dispatch can change (store orders, broker unlocks).</summary>
    internal static (long Store,int Unlocks) Revision(AccountState account)=>(account.NativeArx.Revision,account.NativeProfile.TechBrokerUnlocks.Count);

    // ---------- staged-document index (parsed once per payload instance) ----------
    private sealed record DocumentIndex(HashSet<string> Consumable,List<string> Defaults,List<(string Sku,string[] Items)> Packs);
    private static readonly DocumentIndex Empty=new([],[],[]);
    private static readonly ConditionalWeakTable<string,DocumentIndex> Parsed=new();
    private List<DocumentIndex> Indexes()
    {
        var indexes=new List<DocumentIndex>(Documents.Length);
        foreach(var key in Documents)if(reference(key) is {Status:200} document)indexes.Add(Parsed.GetValue(document.Payload,Index));
        return indexes;
    }
    /// <summary>The modules of a staged store document: the catalogue's "modules", or every featured section's "modules".</summary>
    private static DocumentIndex Index(string payload)
    {
        try
        {
            using var document=JsonDocument.Parse(payload);var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return Empty;
            List<JsonElement> lists=root.TryGetProperty("format",out _)
                ?root.TryGetProperty("modules",out var modules)?[modules]:[]
                :root.EnumerateObject().Select(section=>section.Value).Where(section=>section.ValueKind==JsonValueKind.Object&&section.TryGetProperty("modules",out _))
                    .Select(section=>section.GetProperty("modules")).ToList();
            var index=new DocumentIndex(new(StringComparer.Ordinal),[],[]);
            foreach(var list in lists.Where(value=>value.ValueKind==JsonValueKind.Array))
                foreach(var module in list.EnumerateArray())
                {
                    NativeStoreServices.Offer offer;
                    try{offer=NativeStoreServices.Offer.From(module);}catch(InvalidDataException){continue;}
                    if(offer.Loadouts.Length>0)
                    {
                        // A ship bundle is consumable: its purchase sku and its ship loadout skus are never entitlements (its cosmetic items are).
                        index.Consumable.Add(offer.Sku);foreach(var loadout in offer.Loadouts)index.Consumable.Add(loadout);continue;
                    }
                    if(offer.Items.Length==0)continue;
                    index.Packs.Add((offer.Sku,offer.Items));
                    var names=module.GetProperty("itemslist").EnumerateArray()
                        .Select(item=>item.TryGetProperty("item_name",out var name)&&name.ValueKind==JsonValueKind.String?name.GetString():null).ToArray();
                    if(names.Length>0&&names.All(name=>name is not null&&NativeCarrierVendor.DefaultModule(name) is not null))
                    {index.Defaults.Add(offer.Sku);index.Defaults.AddRange(offer.Items);}
                }
            return index;
        }
        catch(JsonException){return Empty;}
    }
}
