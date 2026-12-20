using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The one faction-id function used by starsystem documents, factioninfo, vouchers, the reputation store and
/// NPC kill victim mapping. PROVEN encoding (35/35 captured factions homed in the listing system):
/// <c>id = (ordinal &lt;&lt; 55) | homeSystemAddress</c>; superpowers are the fixed small ids below.
/// LOCAL POLICY (the pack has no faction ids or home systems, see REPUTATION.md):
/// - home = the faction's one galaxy-wide home from the pack's faction index (<see cref="FactionIndex"/>), so a faction has one
///   id in every system; without an index (or for names it lacks), the system whose pack record lists the faction;
/// - ordinal 0 = the faction controlling that home system, so <c>id == systemAddress</c> names the controller
///   (the captured bounty voucher id = system address is this case);
/// - every other name takes ordinal 1 + SHA-256(name) mod 63, probed upward (wrapping inside 1..63) in ordinal
///   name order, so adding or removing one faction moves no other faction unless their slots collided;
/// - more than 64 names (never seen in a pack system) continue at 64..255 in name order; ordinals stay below 256
///   so every id fits a signed 64-bit integer.
/// </summary>
public static class FactionIdentity
{
    public const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    public const int OrdinalShift=55,HashedOrdinals=64,MaximumOrdinals=256;
    /// <summary>Captured superpower ids (factioninfo names, journal Reputation keys, codex voucher faction 10).</summary>
    public const ulong Empire=2,Federation=3,Independent=4,Alliance=5,PilotsFederation=10;

    public static ulong Compose(int ordinal,ulong homeSystem)
    {
        if(ordinal is <0 or >=MaximumOrdinals)throw new ArgumentOutOfRangeException(nameof(ordinal));
        if(homeSystem==0||homeSystem>SystemMask)throw new ArgumentOutOfRangeException(nameof(homeSystem));
        return (ulong)ordinal<<OrdinalShift|homeSystem;
    }
    public static ulong HomeSystem(ulong factionId)=>factionId&SystemMask;
    public static int Ordinal(ulong factionId)=>(int)(factionId>>OrdinalShift);
    public static bool IsSuperpower(ulong factionId)=>factionId is Empire or Federation or Independent or Alliance or PilotsFederation;
    /// <summary>Superpower rows the captured table carries (2, 3, 5, 10); Independent (4) is never a table entry.</summary>
    public static bool IsStoredSuperpower(ulong factionId)=>factionId is Empire or Federation or Alliance or PilotsFederation;
    /// <summary>Allegiances whose superpower moves with a minor faction (captured: Federation −0.9 for a Federation victim): 2, 3, 5.</summary>
    public static bool IsAlignedSuperpower(ulong factionId)=>factionId is Empire or Federation or Alliance;
    public static string SuperpowerName(ulong factionId)=>factionId switch
    {
        Empire=>"Empire",Federation=>"Federation",Independent=>"Independent",Alliance=>"Alliance",PilotsFederation=>"PilotsFederation",_=>""
    };
    /// <summary>Allegiance code (lowercase letters, see StarsystemDocumentBuilder.Code) → superpower id, 0 when none is known.</summary>
    public static ulong Superpower(string allegianceCode)=>allegianceCode switch
    {
        "empire"=>Empire,"federation"=>Federation,"independent"=>Independent,"alliance"=>Alliance,"pilotsfederation"=>PilotsFederation,_=>0
    };

    /// <summary>
    /// Assigns every distinct name homed in one system an id under the policy above. <paramref name="controller"/> may be empty.
    /// <paramref name="reserved"/> ordinals are already taken by other factions homed there (galaxy index ids): they are never
    /// assigned, and a reserved 0 sends the controller through the hash rule.
    /// </summary>
    public static IReadOnlyDictionary<string,ulong> Assign(ulong homeSystem,string controller,IEnumerable<string> names,IReadOnlySet<int>? reserved=null)
    {
        Compose(0,homeSystem);
        var output=new Dictionary<string,ulong>(StringComparer.Ordinal);
        var used=new bool[MaximumOrdinals];
        foreach(var ordinal in reserved??new HashSet<int>())if(ordinal is >=0 and <MaximumOrdinals)used[ordinal]=true;
        if(controller.Length>0&&!used[0]){output[controller]=Compose(0,homeSystem);used[0]=true;}
        var rest=names.Append(controller).Where(name=>name.Length>0&&!output.ContainsKey(name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Ordinal 0 is reserved for the controller even when there is none.
        if(rest.Length>used.Skip(1).Count(value=>!value))throw new InvalidDataException("A system lists more factions than the faction-id ordinal space holds.");
        foreach(var name in rest)
        {
            int ordinal;
            if(used.Take(HashedOrdinals).Skip(1).All(value=>value))ordinal=Array.FindIndex(used,HashedOrdinals,value=>!value);
            else
            {
                ordinal=Preferred(name);
                while(used[ordinal])ordinal=ordinal==HashedOrdinals-1?1:ordinal+1;
            }
            used[ordinal]=true;output[name]=Compose(ordinal,homeSystem);
        }
        return output;
    }
    private static int Preferred(string name)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes("edo-minor-faction/2:"+name));
        return 1+(int)(BitConverter.ToUInt32(hash,0)%(HashedOrdinals-1));
    }
}
