using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The economic and political summary of the star system a commander save records as current; stored inside the save and served as
/// the private starsystem document. Contract: docs/contracts/core-data/NativeSystemMetadata.md.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeSystemMetadata
{
    public required ulong Address {get;init;}
    public required ulong Id {get;init;}
    public required string Name {get;init;}
    public required ulong LastChanged {get;init;}
    public required ulong CacheUntil {get;init;}
    public required ulong Population {get;init;}
    public required float Wealth {get;init;}
    public required float Security {get;init;}
    public required float StandardOfLiving {get;init;}
    public required float DevelopmentLevel {get;init;}
    public required NativeEmptyObject Distances {get;init;}
    public required NativeEmptyObject Polities {get;init;}
    public required NativeEmptyObject UnownedSettlements {get;init;}

    private const ulong HighestAddress = 0x007F_FFFF_FFFF_FFFF;
    private const int LongestName = 128;

    internal void Validate(ulong currentSystem)
    {
        if (Address != currentSystem || Address > HighestAddress || Id == 0)
            throw new ArgumentException("The system metadata does not identify the current system.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > LongestName || Name.Any(char.IsControl))
            throw new ArgumentException("The system metadata name is not usable.");
        foreach (var rating in (ReadOnlySpan<float>)[Wealth, Security, StandardOfLiving, DevelopmentLevel])
            if (!float.IsFinite(rating) || rating < 0)
                throw new ArgumentException("A system metadata rating is not a finite non-negative number.");
        if (Distances is null || Polities is null || UnownedSettlements is null)
            throw new ArgumentException("The system metadata lacks one of its empty collections.");
    }

    internal string Serialize(ulong currentSystem)
    {
        Validate(currentSystem);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartObject("starsystem");
            json.WriteStartObject("starsystem");
            json.WriteNumber("lastChanged", LastChanged);
            json.WriteNumber("population", Population);
            json.WriteNumber("wealth", Wealth);
            json.WriteNumber("security", Security);
            json.WriteNumber("standardofliving", StandardOfLiving);
            json.WriteNumber("developmentlevel", DevelopmentLevel);
            json.WriteString("name", Name);
            json.WriteNumber("address", Address);
            json.WriteNumber("id", Id);
            Nothing(json, "distances");
            json.WriteEndObject();
            Nothing(json, "polities");
            Nothing(json, "unownedSettlements");
            json.WriteNumber("cacheuntil", CacheUntil);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The three collections are always served empty, whatever instance is stored.</summary>
    private static void Nothing(Utf8JsonWriter json, string member)
    {
        json.WriteStartObject(member);
        json.WriteEndObject();
    }
}
