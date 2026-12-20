using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// Deterministic identities of the NPC shuttle carriers (NPC-CARRIERS.md "Names"): vanity names, owner names and callsigns.
/// <para>POLICY (maintainer, 2026-11-02): real players name carriers in many languages, serious, pompous, humorous and sometimes rude. Two sources:
/// (a) an optional PRIVATE corpus <c>edo-carrier-names/1</c> (<c>{"format":"edo-carrier-names/1","names":[...]}</c>, real vanity names from the
/// community dump, never in Git) recombined word by word (word bigram walk plus first/last-word mixing, seeded per carrier), and an output
/// equal to any corpus name is rejected, so no real name is served verbatim; (b) the built-in clean multilingual lists below (English,
/// Russian and Japanese romanised, German, French, Spanish, Italian, Latin) in serious, pompous and humorous registers. Rude names can only
/// come from the corpus. Every name is printable ASCII of at most <see cref="MaximumLength"/> characters (the owned carrier's name bound is
/// printable ASCII; the wire is hex of UTF-8, NativeSyntheticPlayers.Hex).</para>
/// </summary>
internal static class NpcCarrierNames
{
    internal const string CorpusFormat="edo-carrier-names/1";
    internal const int MaximumLength=32,MaximumCorpusNames=200_000;
    private const string CallsignAlphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static readonly string[] SeriousAdjectives=["Silent","Northern","Distant","Steadfast","Iron","Deep","Golden","Last","First","Eternal",
        "Crimson","Pale","Far","Quiet","Lonely","Wandering","Burning","Frozen","Hidden","Patient","Restless","Faithful","Outer","Twin"];
    private static readonly string[] SeriousNouns=["Horizon","Meridian","Covenant","Bastion","Lantern","Vanguard","Harbour","Compass","Anchor","Pilgrim",
        "Concord","Odyssey","Frontier","Sentinel","Beacon","Voyager","Nomad","Lighthouse","Haven","Ark","Caravan","Drifter","Watch","Wayfarer","Longing"];
    private static readonly string[] PompousAdjectives=["Imperial","Glorious","Magnificent","Sovereign","Majestic","Invincible","Exalted","Resplendent",
        "Indomitable","Illustrious","Unconquerable","Supreme","Venerable","Triumphant"];
    private static readonly string[] PompousNouns=["Dominion","Ascendancy","Triumph","Majesty","Supremacy","Grandeur","Legacy","Empress","Emperor",
        "Throne","Citadel","Colossus","Leviathan","Behemoth","Monarch","Paragon"];
    private static readonly string[] Places=["Achenar","Lave","Sol","Colonia","Deciat","Alioth","Shinrarta","Sirius","Maia","Jameson","Ceos","Leesti",
        "the Void","the Core","the Rim","the Pleiades","Sagittarius","the Bubble"];
    private static readonly string[] Prefixes=["The","ISV","FCS","SV","MV","HMS"];
    private static readonly string[] Numerals=["II","III","IV","V","VII","IX","XII","Prime","Mk II","Alpha","Omega"];
    private static readonly string[] Humorous=["Not A Bus","Are We There Yet","Tritium Junkie","Mostly Harmless","Tickets Please","Slow Boat To Colonia",
        "Floating Parking Lot","Big Brick","Space Minivan","No Refunds","Cargo Cult","Snack Bar Express","Low Expectations","Mind The Gap","Fifteen Minutes",
        "Jump Scare","Box Of Rocks","Parked Here Forever","Taxi Please","Lost Again","Plan B","Insert Coin","Free Parking","Brick Of Destiny",
        "Bad Idea Express","Running Late","The Big Commute","Last Orders","Departure Lounge","Cosmic Bus Stop","Not My Fault","Wrong Turn"];
    private static readonly string[] Foreign=[
        // Russian (romanised)
        "Zarya","Bogatyr","Vostok","Strannik","Sever","Rodina","Sokol","Druzhba","Tishina","Kometa","Mechta","Burevestnik","Zvezdnyi Put","Admiral Kolobok",
        // German
        "Sternenwanderer","Eiserne Faust","Weltenbummler","Morgenrot","Nordwind","Fernweh","Himmelsfestung","Gute Reise","Sternenschiff Heimat",
        // French
        "Belle Etoile","Grand Voyageur","Esprit Libre","Bon Voyage","Croix du Sud","Le Vagabond","Nuit Blanche","La Grande Ourse",
        // Spanish
        "Estrella Errante","Buena Suerte","El Peregrino","Cruz del Sur","Viento Solar","La Esperanza","Mar de Estrellas","El Gato Volador",
        // Italian / Latin
        "Stella Maris","Ad Astra","Per Aspera","Fortuna","Vespucci","Nova Roma","Semper Fidelis","Lux Aeterna",
        // Japanese (romaji)
        "Hoshi Maru","Tsubasa","Kaze no Fune","Yamato","Akatsuki","Hayabusa","Shinkai","Ginga Maru","Tsuki no Michi","Neko Maru"];
    private static readonly string[] OwnerSyllables=["ka","ve","lo","mir","ta","sen","dor","il","ra","vu","nek","sa","tor","bel","oza","rin","ul","mae","quo",
        "zan","eth","gra","hal","jin","kor","lys","mon","nor","pel","qua","sor","tev","ur","vin","wex","yar","zel"];

    /// <summary>A private name corpus, read once (bounded); null when the file is absent or not <see cref="CorpusFormat"/>.</summary>
    internal sealed class Corpus
    {
        internal required IReadOnlyList<string[]> Names{get;init;}
        internal required IReadOnlySet<string> Exact{get;init;}
        internal required IReadOnlyDictionary<string,string[]> Next{get;init;}
        internal required string[] Starts{get;init;}

        internal static Corpus? FromNames(IEnumerable<string> names)
        {
            var kept=new List<string[]>();var exact=new HashSet<string>(StringComparer.Ordinal);
            foreach(var raw in names.Take(MaximumCorpusNames))
            {
                if(Normalize(raw) is not {} name)continue;
                exact.Add(Key(name));
                var words=name.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                if(words.Length>0)kept.Add(words);
            }
            if(kept.Count<2)return null;
            var next=new Dictionary<string,List<string>>(StringComparer.Ordinal);
            void Link(string from,string to){if(!next.TryGetValue(from,out var list))next[from]=list=[];list.Add(to);}
            foreach(var words in kept)
            {
                Link("\u0002",words[0]);
                for(var i=0;i+1<words.Length;i++)Link(words[i],words[i+1]);
                Link(words[^1],"\u0003");
            }
            return new(){Names=kept,Exact=exact,Next=next.ToDictionary(p=>p.Key,p=>p.Value.ToArray(),StringComparer.Ordinal),Starts=next["\u0002"].ToArray()};
        }

        /// <summary>Reads <c>edo-carrier-names/1</c> (at most 16 MiB); null when absent; throws InvalidDataException on a wrong format.</summary>
        internal static Corpus? Load(string? path)
        {
            if(string.IsNullOrWhiteSpace(path)||!File.Exists(path))return null;
            var info=new FileInfo(path);
            if(info.Length>16L<<20)throw new InvalidDataException("The carrier name corpus exceeds its bound.");
            using var document=JsonDocument.Parse(File.ReadAllBytes(path));
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=CorpusFormat
                ||!root.TryGetProperty("names",out var names)||names.ValueKind!=JsonValueKind.Array)
                throw new InvalidDataException("The carrier name corpus is not "+CorpusFormat+".");
            return FromNames(names.EnumerateArray().Where(n=>n.ValueKind==JsonValueKind.String).Select(n=>n.GetString()!));
        }
    }

    /// <summary>Printable ASCII, single spaces, 1..<see cref="MaximumLength"/> characters; null otherwise.</summary>
    internal static string? Normalize(string? text)
    {
        if(text is null)return null;
        var joined=string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        return joined.Length is >0 and <=MaximumLength&&joined.All(c=>c is >=' ' and <='~')?joined:null;
    }
    private static string Key(string name)=>name.ToUpperInvariant();

    /// <summary>
    /// The vanity name of carrier <paramref name="index"/> under <paramref name="seed"/>: with a corpus, a recombined name (never equal to a corpus
    /// name, never already in <paramref name="taken"/>) in 4 of 5 draws; otherwise (or after 24 failed draws) a built-in name. Adds the result to
    /// <paramref name="taken"/> (case-insensitive) so a fleet gets distinct names.
    /// </summary>
    internal static string Name(ulong seed,int index,Corpus? corpus,ISet<string> taken)
    {
        var random=new NpcRandom(NpcRandom.Mix(seed,0x4E414D45UL,(ulong)index));
        for(var attempt=0;attempt<64;attempt++)
        {
            string? name=corpus is not null&&attempt<24&&random.Next(5)!=0?Recombine(corpus,ref random):BuiltIn(ref random);
            if(Normalize(name) is not {} clean||corpus?.Exact.Contains(Key(clean))==true||taken.Contains(Key(clean)))continue;
            taken.Add(Key(clean));return clean;
        }
        var fallback=BuiltIn(ref random)+" "+(index+1).ToString(CultureInfo.InvariantCulture);
        taken.Add(Key(fallback));return Normalize(fallback)??"Shuttle "+(index+1).ToString(CultureInfo.InvariantCulture);
    }

    private static string? Recombine(Corpus corpus,ref NpcRandom random)
    {
        if(random.Next(3)==0)
        {
            // First word(s) of one real name with the last word of another.
            var a=corpus.Names[random.Next(corpus.Names.Count)];var b=corpus.Names[random.Next(corpus.Names.Count)];
            if(ReferenceEquals(a,b)||a.Length+b.Length<2)return null;
            var head=a.Length>1?string.Join(' ',a[..^1]):a[0];
            return head+" "+b[^1];
        }
        var words=new List<string>();var current="\u0002";
        for(var step=0;step<5;step++)
        {
            if(!corpus.Next.TryGetValue(current,out var options)||options.Length==0)break;
            var pick=options[random.Next(options.Length)];
            if(pick=="\u0003")break;
            words.Add(pick);current=pick;
        }
        return words.Count==0?null:string.Join(' ',words);
    }

    private static string BuiltIn(ref NpcRandom random)
    {
        string Pick(string[] list,ref NpcRandom r)=>list[r.Next(list.Length)];
        return random.Next(10) switch
        {
            0 or 1=>Pick(SeriousAdjectives,ref random)+" "+Pick(SeriousNouns,ref random),
            2=>Pick(PompousAdjectives,ref random)+" "+Pick(PompousNouns,ref random),
            3=>Pick(SeriousNouns,ref random)+" of "+Pick(Places,ref random),
            4=>Pick(Prefixes,ref random)+" "+Pick(random.Next(2)==0?SeriousNouns:PompousNouns,ref random),
            5=>Pick(random.Next(2)==0?SeriousNouns:PompousNouns,ref random)+" "+Pick(Numerals,ref random),
            6 or 7=>Pick(Humorous,ref random),
            _=>Pick(Foreign,ref random),
        };
    }

    /// <summary>A synthetic owner commander name (two invented-syllable words, as the synthetic players and owned-carrier crew).</summary>
    internal static string OwnerName(ulong seed,int index)
    {
        var random=new NpcRandom(NpcRandom.Mix(seed,0x4F574E52UL,(ulong)index));
        string Word(ref NpcRandom r)
        {
            var count=2+r.Next(2);var text=new StringBuilder();
            for(var i=0;i<count;i++)text.Append(OwnerSyllables[r.Next(OwnerSyllables.Length)]);
            return char.ToUpperInvariant(text[0])+text.ToString(1,text.Length-1);
        }
        return Word(ref random)+" "+Word(ref random);
    }

    /// <summary>A callsign XXX-XXX ([A-Z0-9]) not in <paramref name="taken"/> (case-insensitive); added to it.</summary>
    internal static string Callsign(ulong seed,int index,ISet<string> taken)
    {
        var random=new NpcRandom(NpcRandom.Mix(seed,0x43414C4CUL,(ulong)index));
        for(var attempt=0;;attempt++)
        {
            var text=new StringBuilder(7);
            for(var i=0;i<6;i++){if(i==3)text.Append('-');text.Append(CallsignAlphabet[random.Next(CallsignAlphabet.Length)]);}
            var callsign=text.ToString();
            if(taken.Add(callsign.ToUpperInvariant())||attempt>4096)return callsign;
        }
    }
}

/// <summary>splitmix64 stream (Steele, Lea, Flood 2014): the deterministic random source of every NPC carrier draw.</summary>
internal struct NpcRandom(ulong state)
{
    private ulong state=state;
    internal static ulong Step(ulong value)
    {
        value+=0x9E3779B97F4A7C15UL;
        var z=value;z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);
    }
    /// <summary>A stable mix of several keys (each folded through one splitmix64 step).</summary>
    internal static ulong Mix(params ulong[] keys){var h=0x6A09E667F3BCC909UL;foreach(var key in keys)h=Step(h^key);return h;}
    internal ulong NextULong(){state+=0x9E3779B97F4A7C15UL;var z=state;z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);}
    internal int Next(int bound)=>bound<=1?0:(int)(NextULong()%(ulong)bound);
    /// <summary>Uniform in [0, 1).</summary>
    internal double NextDouble()=>(NextULong()>>11)*(1.0/(1UL<<53));
}
