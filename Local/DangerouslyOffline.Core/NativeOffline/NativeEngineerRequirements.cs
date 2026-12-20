using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// An engineer's unlock donation (the progression row's quest object). Captured member order: type, qty, progress, target.
/// <see cref="Target"/> is a commodity or ship-material symbol (string), or null for the credit-valued types, which carry target 0
/// (EVIDENCE: the bounty quest's target is the number 0). <see cref="Microresource"/> is a ship material (Raw, Manufactured, Encoded),
/// as throughout shipboard engineering (EVIDENCE: recipe and specials ingredients {type:"microresource",id,qty,name}, e.g. decodedemissiondata
/// 128681632; kind-3 completion 1F03260 parses the reply's microresources with 23FFF00, the craft reply's ship-material parser). <see cref="LegacyMaterial"/> is
/// the type the table used before; the client does not know it (reader 2575C40: kind 5), so stored rows carrying it are read as
/// <see cref="Microresource"/> (<see cref="Normalised"/>).
/// </summary>
internal sealed record EngineerQuest(string Type,long Quantity,string? Target)
{
    internal const string Commodity="commodity",Bounty="bounty",Bond="bond",Credits="credits",Microresource="microresource",LegacyMaterial="material";
    /// <summary>A stored or imported quest object with the legacy "material" type (any case) rewritten to "microresource"; progress,
    /// target and member order are kept. Any other object is returned unchanged.</summary>
    internal static JsonObject Normalised(JsonObject quest)
    {
        if(quest["type"] is JsonValue t&&t.TryGetValue<string>(out var type)&&string.Equals(type,LegacyMaterial,StringComparison.OrdinalIgnoreCase))quest["type"]=Microresource;
        return quest;
    }
    /// <summary>The quest object with <paramref name="progress"/> already contributed.</summary>
    internal JsonObject Document(long progress)=>new()
    {
        ["type"]=Type,["qty"]=Quantity,["progress"]=progress,["target"]=Target is null?JsonValue.Create(0):JsonValue.Create(Target)
    };
}

/// <summary>
/// One shipboard engineer's discovery and unlock rule for the faithful access mode (ENGINEERING.md "Faithful mode").
/// <see cref="KnownAtStart"/>: known to a new commander. <see cref="ReferredBy"/>: the engineer whose first grade-3 craft makes this one
/// known. <see cref="Quest"/>: the unlock donation; null = no donation (the engineer unlocks once known and its meeting requirement is met).
/// <see cref="Source"/>: EVIDENCE (captured) or INFERENCE (public game knowledge, not captured) for the discovery and the quest.
/// </summary>
internal sealed record EngineerRequirement(uint Id,string Name,bool KnownAtStart,uint? ReferredBy,EngineerQuest? Quest,string Source);

/// <summary>
/// Game data for the 25 shipboard engineers (ids and names as in the official progression document). Captured (EVIDENCE):
/// Felicity Farseer's quest (commodity metaalloys 1, unlocked by one PUT crafting/quest/contribute), Marsha Hicks' quest (commodity
/// osmium 10), Tod McQuinn's quest (bounty 100000, target 0), The Dweller referring Lei Cheung and Marsha Hicks on its first grade-3
/// craft (journal: both progress events in the same second as that craft), and Lei Cheung going from Known to Unlocked with no donation.
/// Everything else is INFERENCE from public game knowledge and is unverified against the official server, in particular the quests
/// themselves and the referral pairs other than The Dweller's. Quest type names: EVIDENCE (static, image ed5a8f8c) progression reader
/// 2575C40 recognises exactly "bond" (2), "bounty" (1), "microresource" (3), "commodity" (4) and "credits" (0), case-insensitively;
/// anything else is kind 5. Kinds 3 and 4 read target as a string, kinds 1 and 2 as a number. The five ship-material quests therefore
/// use "microresource" with the lowercase material symbol as target (INFERENCE: the spelling of recipe and specials ingredient names,
/// which the workshop resolves by name through the same microresource table, 1F079D0); contribute completion 1F03260 kind 3 reads the
/// reply's microresources member (ENGINEERING.md "Unlock donation").
/// Meeting requirements (ranks, travel distance, invitation missions, statistics) are <see cref="NativeEngineerInvites.Ship"/> (spec section 3.1).
/// </summary>
internal static class NativeEngineerRequirements
{
    private const uint Didi=300000,Turner=300010,Tarquin=300030,Sarge=300040,Nemo=300050,Ryder=300080,Tani=300090,Farseer=300100,
        RamTah=300110,Cheung=300120,Olmanova=300130,Dekker=300140,Hicks=300150,Martuuk=300160,Dweller=300180,Qwent=300200,Jean=300210,
        Palin=300220,Jameson=300230,Ishmaak=300250,McQuinn=300260,Fortune=300270,Brandon=300280,Dorn=300290,Sedesi=300300;
    private static EngineerQuest Goods(string symbol,long quantity)=>new(EngineerQuest.Commodity,quantity,symbol);
    private static EngineerQuest Data(string symbol,long quantity)=>new(EngineerQuest.Microresource,quantity,symbol);
    private const string Inference="INFERENCE",Evidence="EVIDENCE";

    internal static readonly IReadOnlyDictionary<uint,EngineerRequirement> All=new EngineerRequirement[]
    {
        new(Farseer,"Felicity Farseer",true,null,Goods("metaalloys",1),Evidence+" (quest); INFERENCE (known at start)"),
        new(Martuuk,"Elvira Martuuk",true,null,Goods("soontillrelics",3),Inference),
        new(Dweller,"The Dweller",true,null,new(EngineerQuest.Credits,500_000,null),Inference),
        new(Ryder,"Liz Ryder",true,null,Goods("landmines",200),Inference),
        new(McQuinn,"Tod 'The Blaster' McQuinn",true,null,new(EngineerQuest.Bounty,100_000,null),Evidence+" (quest); INFERENCE (known at start)"),
        new(Cheung,"Lei Cheung",false,Dweller,Goods("gold",200),Evidence+" (referral); INFERENCE (quest)"),
        new(Hicks,"Marsha Hicks",false,Dweller,Goods("osmium",10),Evidence),
        new(Nemo,"Zacariah Nemo",false,Martuuk,Goods("xihecompanions",25),Inference),
        new(Qwent,"Marco Qwent",false,Martuuk,Goods("modularterminals",25),Inference),
        new(Brandon,"Mel Brandon",false,Martuuk,new(EngineerQuest.Bounty,100_000,null),Inference),
        new(Tani,"Hera Tani",false,Ryder,Goods("kamitracigars",50),Inference),
        new(Dorn,"Etienne Dorn",false,Ryder,Goods("occupiedcryopod",25),Inference),
        new(Jean,"Selene Jean",false,McQuinn,Goods("painite",10),Evidence+" (referral); INFERENCE (quest)"),
        new(Olmanova,"Petra Olmanova",false,McQuinn,Goods("progenitorcells",200),Evidence+" (referred by McQuinn, capture full-20261108-114451); INFERENCE (quest)"),
        new(Ishmaak,"Juri Ishmaak",false,Farseer,new(EngineerQuest.Bond,100_000,null),Inference),
        new(Didi,"Didi Vatermann",false,Jean,Goods("lavianbrandy",50),Inference),
        new(Turner,"Bill Turner",false,Jean,Goods("bromellite",50),Inference),
        new(Tarquin,"Broo Tarquin",false,Tani,Goods("fujintea",50),Inference),
        new(Fortune,"Tiana Fortune",false,Tani,Data("decodedemissiondata",50),Inference),
        new(Sarge,"The Sarge",false,Ishmaak,Data("shieldpatternanalysis",50),Inference),
        new(Dekker,"Colonel Bris Dekker",false,Ishmaak,new(EngineerQuest.Bond,1_000_000,null),Inference),
        new(RamTah,"Ram Tah",false,Cheung,Data("scandatabanks",50),Inference),
        new(Palin,"Professor Palin",false,Qwent,Data("unknownenergysource",25),Inference),
        new(Jameson,"Lori Jameson",false,Qwent,Goods("konggaale",25),Inference),
        new(Sedesi,"Chloe Sedesi",false,Qwent,Data("unknownenergysource",25),Inference),
    }.ToDictionary(row=>row.Id);

    internal static EngineerRequirement? Find(uint id)=>All.GetValueOrDefault(id);
    // These two were seen going straight from Known to Unlocked. Only the explicit
    // compatibility mode and pre-invitation saves retain that exception.
    internal static bool CapturedDirectUnlock(uint id)=>id is Cheung or Jean;
    /// <summary>The engineers a grade-3 craft at <paramref name="referrer"/> makes known.</summary>
    internal static IEnumerable<EngineerRequirement> ReferredBy(uint referrer)=>All.Values.Where(row=>row.ReferredBy==referrer).OrderBy(row=>row.Id);
}
