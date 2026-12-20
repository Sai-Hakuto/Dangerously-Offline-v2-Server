using System.Globalization;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>One commodity of the workspace-wide definitions kept in the state file. Contract: docs/contracts/core-data/NativeUniverseResources.md.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeCommodityDefinition
{
    public required uint Id{get;init;}
    public required string Name{get;init;}
    public required decimal MeanCost{get;init;}
    public uint Display{get;init;}=1;
    public uint CarrierDisplay{get;init;}=1;

    /// <summary>The row of GET resources/commodities; the mean cost is served as text with its stored scale.</summary>
    internal object Public() => new
    {
        id = Id,
        name = Name,
        cost_mean = MeanCost.ToString(CultureInfo.InvariantCulture),
        display = Display,
        carrierdisplay = CarrierDisplay
    };

    internal const decimal HighestMeanCost = 9_000_000_000_000m;
    internal const int LongestName = 200;
    internal const uint HighestDisplay = 2;

    internal bool Sound() => Id != 0
        && Name is { Length: > 0 and <= LongestName } && Name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '_')
        && MeanCost is >= 0 and <= HighestMeanCost
        && Display <= HighestDisplay && CarrierDisplay <= HighestDisplay;
}

/// <summary>One permit of the workspace-wide definitions: the systems it opens.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativePermitDefinition
{
    public required uint Id{get;init;}
    public string Description{get;init;}="";
    public required IReadOnlyList<ulong> Systems{get;init;}

    /// <summary>The row of GET resources/permits.</summary>
    internal object Public() => new { id = Id, description = Description, systems = Systems };

    internal const uint HighestId = ushort.MaxValue;
    internal const int LongestDescription = 4096;
    internal const int MostSystems = 65_536;

    internal bool Sound()
    {
        if (Id > HighestId || Description is not { Length: <= LongestDescription } || Systems is not { Count: <= MostSystems }) return false;
        var seen = new HashSet<ulong>();
        foreach (var system in Systems)
            if (system == 0 || !seen.Add(system)) return false;
        return true;
    }
}

/// <summary>The commodity and permit definitions of the state file: the fallback answers of the two resource routes.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeUniverseResources
{
    public IReadOnlyList<NativeCommodityDefinition> Commodities{get;init;}=[];
    public IReadOnlyList<NativePermitDefinition> Permits{get;init;}=[];

    private const int MostCommodities = 16_384, MostPermits = 4096;

    internal void Validate()
    {
        if (Commodities is not { Count: <= MostCommodities } || Permits is not { Count: <= MostPermits }
            || Commodities.Contains(null!) || Permits.Contains(null!))
            throw new ArgumentException("The stored universe resources are incomplete or exceed their bounds.");

        var commodityIds = new HashSet<uint>();
        var commodityNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var permitIds = new HashSet<uint>();
        foreach (var commodity in Commodities)
            if (!commodityIds.Add(commodity.Id) || (commodity.Name is not null && !commodityNames.Add(commodity.Name)))
                throw new ArgumentException("Two stored commodities share an identity or a name.");
        foreach (var permit in Permits)
            if (!permitIds.Add(permit.Id))
                throw new ArgumentException("Two stored permits share an identity.");

        foreach (var commodity in Commodities)
            if (!commodity.Sound())
                throw new ArgumentException("A stored commodity definition is not valid.");
        foreach (var permit in Permits)
            if (!permit.Sound())
                throw new ArgumentException("A stored permit definition is not valid.");
    }
}
