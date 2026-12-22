namespace DangerouslyOffline.Core;

// A module kept in station storage. The slot id is the entry's identity within the save and is never given out twice.
public sealed record NativeStoredModule : StateRecord
{
    public required uint SlotId { get; init; }          public required string SystemName { get; init; }
    public required ulong MarketId { get; init; }       public required bool InTransit { get; init; }
    public required ulong TransferTime { get; init; }   public required long Value { get; init; }
    public required NativeModuleSnapshot Module { get; init; }       // the stored form of a fitted module
    /// <summary>The system of <see cref="MarketId"/> (entries stored before this field existed have none: quoted at distance 0).</summary>
    public ulong? SystemAddress{get;init;}
    /// <summary>Unix time a remote transfer (shipyard/modules/transfer) completes; the entry is in transit until then.</summary>
    public long? ArrivalTime{get;init;}
    /// <summary>Whether the entry is still travelling at <paramref name="now"/> (a legacy in-transit entry without an arrival stays in transit).</summary>
    internal bool Travelling(long now)=>InTransit&&(ArrivalTime is not {} arrival||now<arrival);
    /// <summary>
    /// The persisted storage identity floor shared by station outfitting and the managed fleet editor.
    /// Read it from the save before removing any entry; legacy files without the mark fall back to the highest present id.
    /// </summary>
    internal static uint HighWater(NativeCommanderSave save)=>
        Math.Max(save.StorageSlotHighWater,save.StoredModules.Count==0?0:save.StoredModules.Max(value=>value.SlotId));
    /// <summary>Allocates the next never-reused storage id and advances <paramref name="highWater"/>; persist it as StorageSlotHighWater.</summary>
    internal static uint Allocate(ref uint highWater,IReadOnlyCollection<NativeStoredModule> storage)
    {
        if(storage.Count>=NativeShipyardServices.StorageCapacity)throw new NativeDataException(409,"Native module storage is full.");
        var floor=Math.Max(highWater,storage.Count==0?0:storage.Max(value=>value.SlotId));
        if(floor>=uint.MaxValue-1)throw new NativeDataException(409,"Native storage identities are exhausted.");
        highWater=floor+1;
        return highWater;
    }

    private const int MostEntries = 1024, MostSystemNameLength = 200, MostPriority = 4;
    private const uint FullHealth = 1_000_000;

    private static ArgumentException Refuse(string what) => new("Native module storage: " + what + ".");

    // The check of a save's storage list. A stored module is always a catalogue module under its real identity;
    // only the default it remembers may carry identity 0.
    internal static void Validate(IReadOnlyList<NativeStoredModule>? entries, NativeSavegameCatalogue catalogue)
    {
        if (entries is null || entries.Count > MostEntries) throw Refuse("the list is missing or too long");
        if (catalogue?.Modules is not { } definitions) throw Refuse("the catalogue has no module list");
        var listed = new HashSet<(uint Id, string Name)>();
        foreach (var definition in definitions)
            if (definition?.Name is not null) listed.Add((definition.Id, definition.Name));

        var slots = new HashSet<uint>();
        foreach (var entry in entries)
        {
            if (entry is null || !slots.Add(entry.SlotId)) throw Refuse("every entry needs its own slot id");
            if (string.IsNullOrWhiteSpace(entry.SystemName) || entry.SystemName.Length > MostSystemNameLength || entry.SystemName.Any(char.IsControl))
                throw Refuse("an entry has no usable system name");
            if (entry.Value < 0) throw Refuse("an entry has a negative value");
            if (entry.Module is not { } module) throw Refuse("an entry holds no module");
            if (module.Priority > MostPriority || module.HealthMillion > FullHealth) throw Refuse("a stored module has a priority or health out of range");
            if (module.Id == 0 || module.Name is null || !listed.Contains((module.Id, module.Name))) throw Refuse("a stored module is not a catalogue module");
            if (module.Default is { } standard && (standard.Name is null || !listed.Contains((standard.Id, standard.Name))))
                throw Refuse("the default of a stored module is not a catalogue module");
            module.Engineering?.Validate();
        }
    }
}
