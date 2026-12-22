namespace DangerouslyOffline.Core;

/// <summary>
/// Everything the server knows about one commander's native state, as state.json stores it. What the editors and the
/// station services may change is mirrored in the account's inventory and written back from there.
/// </summary>
public sealed record NativeCommanderSave : StateRecord, System.Text.Json.Serialization.IJsonOnDeserialized
{
    private NativeSavegameSnapshot snapshot=null!;
    public required NativeSavegameSnapshot Snapshot { get=>snapshot; init=>snapshot=value; }
    public required NativeSavegameCatalogue Catalogue { get; init; }      public required NativeFullSavegameProfile Profile { get; init; }
    public NativeSystemMetadata? SystemMetadata { get; init; }            public NativeSavegameUploadState? UploadState { get; init; }
    public IReadOnlyList<NativeStoredModule> StoredModules { get; init; } = Array.Empty<NativeStoredModule>();
    /// <summary>Highest storage slot id ever allocated by station outfitting; ids are never reused. Absent in older files (0).</summary>
    public uint StorageSlotHighWater {get;init;}
    /// <summary>Unix milliseconds of the last PUT commander/avatar (avatarslots slot time). Absent in older files (0).</summary>
    public long AvatarUpdatedMs {get;init;}
    /// <summary>
    /// Every Holo-Me save slot once a second one exists (NativeAvatarSlots). Absent (null, not written) in older files and while only one slot
    /// exists: the single slot then is the profile avatar. The active slot's look is always the profile's (the stored copy is replaced on read).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NativeAvatarSlot>? AvatarSlots {get;init;}
    /// <summary>Index of the active Holo-Me slot in <see cref="AvatarSlots"/>. Absent (0, not written) in older files and without stored slots.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ActiveAvatarSlot {get;init;}
    /// <summary>Local test starter only. A blank avatar can echo the client's default gender on entry.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalTestStarter { get; init; }
    /// <summary>Highest vessel id ever allocated or removed; purchased and cloned vessels never reuse an id. Absent in older files (0).</summary>
    public uint VesselIdHighWater {get;init;}
    /// <summary>Server-owned on-foot state (vessel/disembark until vessel/embark), see NativeOnFoot. Absent in older files (aboard).</summary>
    public NativeOnFoot? OnFoot {get;init;}
    /// <summary>Server-owned Apex taxi booking (PUT taxi/booking until the ride ends or DELETE), see NativeTaxiServices. Absent in older files (none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeTaxiBooking? TaxiBooking {get;init;}
    /// <summary>
    /// The current-system key the save carried for the current ship's system when a long-range taxi ride took the commander away from it
    /// (NativeTaxiServices: the jump back into that system and the reunion use it, so an imported key is never replaced). Server-owned; absent
    /// (null, not written) otherwise and in older files.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeSystemKeyPin? ShipSystemKey {get;init;}
    /// <summary>
    /// Server-authoritative merc coin balance (NativeMercCoinPolicy): earned by mercenary mission turn-ins, spent at engineers (coins
    /// pricing) and on coin-priced outfitting offers. Served as commander.mercCoins. Absent in older files (0). Never taken from a
    /// savegame upload (its commander allowlist has no coin member).
    /// </summary>
    public long MercCoins {get;init;}
    /// <summary>
    /// This week's merc coin earnings (NativeMercCoinPolicy.Earn: raw and credited after the official caps), served as commander.mercCoinThisWeek and
    /// mercCoinsInWeekAdjusted while the week is current. Absent (null, not written) in older files and until the first earning.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeMercCoinWeek? MercCoinWeek {get;init;}
    /// <summary>
    /// Server-owned ledger of hull slots a mod changed in this save (NativeHullSlotMigration): slots the server inserted into a hull definition
    /// ("added") and slots whose class a paired bundle declared ("resized"). Only these are ever removed or emptied again when the mod is
    /// disabled. Absent (null, not written) in every save no hull slot mod touched. Never taken from a savegame upload or the save module.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NativeModHullSlot>? ModHullSlots {get;init;}
    /// <summary>Impounded vessels and their release fees (resurrect type=recover until crime/vessel/release). Absent in older files (none).</summary>
    public IReadOnlyDictionary<uint,long> Impounds {get=>impounds;init=>impounds=value??new Dictionary<uint,long>();}
    private readonly IReadOnlyDictionary<uint,long> impounds=new Dictionary<uint,long>();
    private readonly IReadOnlyList<NativeMaterialStack> materials = Array.Empty<NativeMaterialStack>();
    private IReadOnlyDictionary<uint,NativeShipLabel> shipLabels=new Dictionary<uint,NativeShipLabel>();
    private int shipLabelFormat=CurrentShipLabelFormat;
    private readonly IReadOnlyDictionary<uint,IReadOnlyList<NativeLaunchbayEntry>> launchBays=new Dictionary<uint,IReadOnlyList<NativeLaunchbayEntry>>();
    private readonly IReadOnlyDictionary<uint,NativeShipTransit> shipTransits=new Dictionary<uint,NativeShipTransit>();
    private readonly IReadOnlyList<NativeInboxMessage> inbox=[];
    // A file written before these two members existed hands null to their setters when it is read
    // (the generated constructor does that for every optional member a file lacks): null means empty.
    public IReadOnlyList<NativeMaterialStack> Materials { get => materials; init => materials = value is null ? Array.Empty<NativeMaterialStack>() : value; }
    public IReadOnlyDictionary<uint, NativeShipLabel> ShipLabels { get => shipLabels; init => shipLabels = value is null ? new Dictionary<uint, NativeShipLabel>() : value; }
    /// <summary>
    /// Ship label text form. 1: plain text (what every served document carries). Absent (0) in files written before it existed,
    /// whose labels may still be hex-encoded UTF-8 as the livery request sends them; those are decoded once on load
    /// (OnDeserialized) and the file is marked 1, so a plain label that merely looks like hex is never decoded again.
    /// </summary>
    public int ShipLabelFormat {get=>shipLabelFormat;init=>shipLabelFormat=value;}
    internal const int CurrentShipLabelFormat=1;
    private int shipWearFormat=CurrentShipWearFormat;
    /// <summary>
    /// Ship wear form. 1: health.integrity and health.paintwork are wear (0 = new), the official meaning every repair price uses.
    /// Absent (0) in files written before it existed, when shipyard purchases, rebuys and the starter factory stamped both at 1e6
    /// (full wear: a new hull showed 0% integrity and a full integrity repair). Such files are migrated once on load (OnDeserialized):
    /// a vessel whose integrity AND paintwork are both exactly 1e6 carries that stamp and is set to 0/0; every other value is real wear
    /// and is kept. The file is marked 1, so a later genuine 1e6/1e6 is never cleared.
    /// </summary>
    public int ShipWearFormat {get=>shipWearFormat;init=>shipWearFormat=value;}
    internal const int CurrentShipWearFormat=1;

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        if(shipLabelFormat<CurrentShipLabelFormat)
        {
            shipLabels=shipLabels.ToDictionary(pair=>pair.Key,pair=>pair.Value is null?pair.Value!:pair.Value with{
                Name=NativeLiveryServices.DecodeLegacy(pair.Value.Name,NativeLiveryServices.MaximumName),Ident=NativeLiveryServices.DecodeLegacy(pair.Value.Ident,NativeLiveryServices.MaximumIdent)});
            shipLabelFormat=CurrentShipLabelFormat;
        }
        if(shipWearFormat<CurrentShipWearFormat)
        {
            if(snapshot?.Vessels is {} vessels&&vessels.Any(StampedWear))
                snapshot=snapshot with{Vessels=vessels.Select(ship=>ship is not null&&StampedWear(ship)?ship with{Health=ship.Health with{IntegrityMillion=0,PaintworkMillion=0}}:ship).ToArray()};
            shipWearFormat=CurrentShipWearFormat;
        }
    }
    private static bool StampedWear(NativeShipSnapshot? ship)=>ship?.Health is {IntegrityMillion:1_000_000,PaintworkMillion:1_000_000};
    /// <summary>Server-owned launch-bay tree per ship id (NativeLaunchbay). Absent in older files (no bays until the first reconciling commit).</summary>
    public IReadOnlyDictionary<uint,IReadOnlyList<NativeLaunchbayEntry>> LaunchBays {get=>launchBays;init=>launchBays=value??new Dictionary<uint,IReadOnlyList<NativeLaunchbayEntry>>();}
    /// <summary>Ordered ship transfers by vessel id (see NativeShipTransit). Absent in older files (empty).</summary>
    public IReadOnlyDictionary<uint,NativeShipTransit> ShipTransits {get=>shipTransits;init=>shipTransits=value??new Dictionary<uint,NativeShipTransit>();}
    /// <summary>Server-owned inbox, newest first. Absent in older files (empty).</summary>
    public IReadOnlyList<NativeInboxMessage> Inbox {get=>inbox;init=>inbox=value??[];}

    private const ulong SystemMask = 0x007F_FFFF_FFFF_FFFFUL;

    private static ArgumentException Unsound(string what) => new("Native save: " + what + ".");

    // Proves the whole save, in a fixed order, and makes the editable inventory from it. The account only supplies
    // whose save this must be and the id the inventory gets; nothing is changed.
    public CommanderState CreateInventory(AccountState account, long revision)
    {
        NativeFullSavegameDocument.SerializeComplete(Snapshot, Catalogue, Profile);
        SystemMetadata?.Validate(Profile.CurrentSystem);
        NativeSavegameUpload.Validate(this);
        NativeStoredModule.Validate(StoredModules, Catalogue);
        NativeMaterials.Validate(Materials);
        NativeLaunchbay.Validate(this);
        NativeTaxiBooking.Validate(TaxiBooking);
        NativeAvatarSlots.Validate(this);
        if (ShipSystemKey is { } pin)
        {
            // A key kept for the ship's system while the commander is away: a real system and a key that fits it.
            if (pin.System is 0 or > SystemMask || pin.Key is null
                || !ulong.TryParse(pin.Key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var key)
                || key.ToString(System.Globalization.CultureInfo.InvariantCulture) != pin.Key || !NativeSystemKeys.Accepted(pin.System, key))
                throw Unsound("the kept ship system key does not fit its system");
        }
        NativeShipTransit.Validate(ShipTransits, Snapshot);
        NativeInboxMessage.Validate(Inbox);
        if (MercCoins is < 0 or > NativeMercCoinPolicy.MaximumBalance) throw Unsound("the merc coin balance is out of range");
        if (MercCoinWeek is { Valid: false }) throw Unsound("the merc coin week is out of range");
        if (!DangerouslyOffline.Client.NativeClientBuild.IsRecognizedBuild(Catalogue.PinnedVersion)) throw Unsound("the catalogue names an unknown game build");

        if ((Snapshot.Location.Address & SystemMask) != Profile.CurrentSystem) throw Unsound("the commander is not in the declared current system");
        if (!AwayByTaxi)
            foreach (var vessel in Snapshot.Vessels)
                if (vessel.Id == Snapshot.CurrentVesselId && (vessel.Location.Address & SystemMask) != Profile.CurrentSystem)
                    throw Unsound("the current ship is not in the declared current system");

        var inventory = NativeCommanderProjection.CreateInventory(Snapshot, Catalogue, account.NativeUserId, account.Commander.Id, Profile.Name, revision);
        foreach (var row in Materials)
            if (row.Quantity > 0)
                inventory.Materials.Add(new InventoryStack
                {
                    Id = row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Name = row.Name, Category = row.Type, Quantity = row.Quantity
                });

        if (ShipLabels is null) throw Unsound("the ship labels are missing");
        foreach (var (vessel, label) in ShipLabels)
        {
            if (!Snapshot.Vessels.Any(ship => ship.Id == vessel)) throw Unsound("a label names a vessel the save does not hold");
            if (label?.Name is not { } name || label.Ident is not { } ident || name.Any(char.IsControl) || ident.Any(char.IsControl))
                throw Unsound("a ship label is incomplete or holds a control character");
            if (name.Length > NativeLiveryServices.MaximumName || ident.Length > NativeLiveryServices.MaximumIdent || (name.Length > 0 && string.IsNullOrWhiteSpace(name)))
                throw Unsound("a ship label is too long or blank");
        }
        foreach (var ship in inventory.Ships)
        {
            if (!uint.TryParse(ship.Id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                || !ShipLabels.TryGetValue(id, out var label)) continue;
            ship.Ident = label.Ident;
            if (label.Name.Length > 0) ship.Name = label.Name;
        }
        return UnknownMembers.Carry(account.Commander, inventory);
    }

    /// <summary>
    /// The commander is away from the current ship by taxi: a taxi ride under way (a boarded booking, not on foot) or on foot at a market the
    /// ship is not at (<see cref="NativeOnFoot.MarketId"/>). Only then may the ship be in another system than <see cref="NativeFullSavegameProfile.CurrentSystem"/>
    /// (a long-range ride leaves it docked at the source, EVIDENCE TAXI.md); the long-range rules keep every other case unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AwayByTaxi => OnFoot is null ? TaxiBooking is { Boarded: true, Dropship: false } : OnFoot.MarketId is not null;

    public string SerializeCurrent(AccountState account)
    {
        NativeCommanderSave current = this.ExportCurrent(account); // the save as this account holds it now
        // Served notoriety is the decayed count (NativeNotoriety); the stored count and its decay mark are not changed by a read.
        current = current with { Profile = current.Profile with { Notoriety = NativeNotoriety.Effective(current.Profile.Notoriety, account.NativeCombat.NotorietyPlayedAt, NativeNotoriety.Played(account)) } };
        // The owned fleet carrier (top-level "fleetCarrier", NativeCarrierVendor) is server state, composed last.
        // A vessel with a refinery fitted carries the server's bins (NativeRefinery.Compose), so a relogged client restores them.
        // A 337337 commander's legalStates and ship notoriety come from the crime2 ledger (NativeCrime2Services.ComposeSavegame; legacy: unchanged).
        // The planetary mining game constants (top-level "constants", NativePlanetaryMining.ComposeConstants): without them a Rhino deposit reads "0 of 0".
        // The four merc coin caps go in first (NativeMercCoinPolicy.ComposeConstants), so the captured order (MercCoin* before PlanetaryDeposit*) holds.
        var document=NativeCrime2Services.ComposeSavegame(NativeCarrierVendor.ComposeSavegame(NativePlanetaryMining.ComposeConstants(NativeMercCoinPolicy.ComposeConstants(ComposeMercCoins(ComposeVanity(NativeRefinery.Compose(NativeProfileImport.Compose(NativeLaunchbay.Compose(NativeMaterials.Compose(NativeSavegameUpload.Compose(NativeFullSavegameDocument.SerializeComplete(current.Snapshot, current.Catalogue, current.Profile),current),current.Materials),current),account),current,account),current),current,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))),account),account);
        return NativeSurfaceResume.Compose(document,current,account);
    }

    /// <summary>
    /// commander.mercCoins, the balance the client shows (X-177: savegame commander member mercCoins, missing = 0). Every captured
    /// official savegame (25/25) carries mercCoins, mercCoinThisWeek and mercCoinsInWeekAdjusted as integers in that order at the end
    /// of commander; the two weekly members were 0 in all of them. Served from <see cref="MercCoinWeek"/> while its week is current
    /// (NativeMercCoinPolicy.Served: raw coins earned this week, coins credited after the caps), else 0 (INFERRED meaning, decision D64).
    /// </summary>
    internal static string ComposeMercCoins(string document,NativeCommanderSave current,long nowUnix)
    {
        var root=System.Text.Json.Nodes.JsonNode.Parse(document)!.AsObject();
        if(root["commander"] is not System.Text.Json.Nodes.JsonObject commander)return document;
        var (thisWeek,adjusted)=NativeMercCoinPolicy.Served(current.MercCoinWeek,nowUnix);
        commander["mercCoins"]=current.MercCoins;commander["mercCoinThisWeek"]=thisWeek;commander["mercCoinsInWeekAdjusted"]=adjusted;
        return root.ToJsonString();
    }

    /// <summary>Labelled ships carry their vanity object (NativeLiveryServices.Vanity); unlabelled ships stay as written.</summary>
    private static string ComposeVanity(string document,NativeCommanderSave current)
    {
        if(current.ShipLabels.Count==0)return document;
        var root=System.Text.Json.Nodes.JsonNode.Parse(document)!.AsObject();
        if(root["vessels"] is not System.Text.Json.Nodes.JsonArray vessels)return document;
        foreach(var vessel in vessels.OfType<System.Text.Json.Nodes.JsonObject>())
            if(vessel["id"] is System.Text.Json.Nodes.JsonValue id&&id.TryGetValue<uint>(out var key)&&vessel["type"]?.GetValue<string>()!="humanoid"
                &&current.ShipLabels.TryGetValue(key,out var label))
                vessel["vanity"]=NativeLiveryServices.Vanity(label);
        return root.ToJsonString();
    }

    // The save with the account's inventory written back into it: credits, cargo, module settings, material
    // quantities and the commander name. Neither the save nor the account changes.
    public NativeCommanderSave ExportCurrent(AccountState account)
    {
        var inventory = account.Commander;
        var edited = NativeCommanderProjection.ApplyInventory(Snapshot, Catalogue, account.NativeUserId, inventory, Materials.Count > 0);
        var held = NativeMaterials.Apply(Materials, inventory);
        return this with { Snapshot = edited, Materials = held, Profile = Profile with { Name = inventory.Name } };
    }

    // The whole check of an account: the save is sound, the inventory fits into it, the served document can be made.
    public void ValidateCurrent(AccountState account)
    {
        CreateInventory(account, account.Commander.Revision);
        SerializeCurrent(account);
    }
}
// The name and the ident a commander gave a ship.
public sealed record NativeShipLabel(
    string Name, string Ident) : StateRecord;
/// <summary>A system and the systemKey the save carried for it (<see cref="NativeCommanderSave.ShipSystemKey"/>).</summary>
public sealed record NativeSystemKeyPin(ulong System,string Key) : StateRecord;
