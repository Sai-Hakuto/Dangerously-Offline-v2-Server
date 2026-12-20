namespace DangerouslyOffline.Core.Economy.FactionWars;

public enum Relation{Neutral,Allied,Hostile}
/// <summary>6.6 character from the faction's ethos (BgsFaction.Ethos: social, auth, corp, crim).</summary>
public enum Character{Other,Social,Authoritarian,Corporate,Criminal}
/// <summary>6.10 government family of the political alignment profile (owner FW-D27).</summary>
public enum GovernmentFamily{Unknown,Democratic,Corporate,Authoritarian,Anarchic}
/// <summary>6.10 security stance: law-and-order, permissive, anarchy.</summary>
public enum Stance{Anarchy=-1,Permissive=0,Law=1}

/// <summary>What relations and character need of a faction: superpower allegiance, government and ethos (pack text; "" unknown).</summary>
public readonly record struct FactionTraits(string Allegiance,string Government,string Ethos)
{
    public static FactionTraits Of(BgsFaction f)=>new(f.Allegiance,f.Government,f.Ethos);
    public static FactionTraits Of(string allegiance,string government)
        =>new(allegiance,government,StarsystemDocumentBuilder.FactionType(StarsystemDocumentBuilder.Government(government),StarsystemDocumentBuilder.Code(allegiance)));
}

/// <summary>A faction's political alignment profile (owner FW-D27): superpower, government family, security stance; derived from the pack.</summary>
public readonly record struct Alignment(string Power,GovernmentFamily Family,Stance Stance);

/// <summary>
/// 6.6.1 relations from the shared political alignment system (owner decision FW-D27, 2026-11-20; formula maintainer FW-D30):
/// R = static ideological base (profile distance: R_power + R_family + R_stance) + a dynamic part (co-belligerents drift closer, recent opponents
/// apart; it decays toward 0 with a 30-day half-life and is bounded by ±2.5, so it can flip a neutral pair but never makes ideological enemies allies).
/// Allied at R ≥ 2, hostile at R ≤ −3.
/// </summary>
public static class Relations
{
    private static string Power(string allegiance)=>StarsystemDocumentBuilder.Code(allegiance??"") switch
    {
        "federation" =>"federation","empire" =>"empire","alliance" =>"alliance","independent" =>"independent",_ =>"",
    };
    /// <summary>The alignment profile: the government family and stance from the government, else from the ethos.</summary>
    public static Alignment Profile(FactionTraits t)
    {
        var family=StarsystemDocumentBuilder.Government(t.Government??"") switch
        {
            "democracy" or "confederacy" or "cooperative" =>GovernmentFamily.Democratic,
            "corporate" =>GovernmentFamily.Corporate,
            "dictatorship" or "feudal" or "patronage" or "theocracy" or "communism" or "prisoncolony" =>GovernmentFamily.Authoritarian,
            "anarchy" =>GovernmentFamily.Anarchic,
            _ =>(t.Ethos??"") switch{"social"=>GovernmentFamily.Democratic,"corp"=>GovernmentFamily.Corporate,"auth"=>GovernmentFamily.Authoritarian,"crim"=>GovernmentFamily.Anarchic,_=>GovernmentFamily.Unknown},
        };
        var stance=family switch{GovernmentFamily.Authoritarian=>Stance.Law,GovernmentFamily.Anarchic=>Stance.Anarchy,_=>Stance.Permissive};
        return new(Power(t.Allegiance??""),family,stance);
    }
    /// <summary>R_power: same superpower +2; both independent 0; independent vs superpower −1; two superpowers −2; unknown 0.</summary>
    public static int PowerScore(string a,string b)
    {
        var (x,y)=(Power(a),Power(b));
        if(x.Length==0||y.Length==0)return 0;
        if(x==y)return x=="independent"?0:2;
        return x=="independent"||y=="independent"?-1:-2;
    }
    /// <summary>R_family: same family +1; democratic vs authoritarian −2; corporate vs anarchic −2; any other different pair −1; unknown 0.</summary>
    public static int FamilyScore(GovernmentFamily a,GovernmentFamily b)
    {
        if(a==GovernmentFamily.Unknown||b==GovernmentFamily.Unknown)return 0;
        if(a==b)return 1;
        static bool Pair(GovernmentFamily a,GovernmentFamily b,GovernmentFamily x,GovernmentFamily y)=>a==x&&b==y||a==y&&b==x;
        return Pair(a,b,GovernmentFamily.Democratic,GovernmentFamily.Authoritarian)||Pair(a,b,GovernmentFamily.Corporate,GovernmentFamily.Anarchic)?-2:-1;
    }
    /// <summary>R_stance: same security stance +1; one step apart 0; law-and-order vs anarchy −2.</summary>
    public static int StanceScore(Stance a,Stance b)=>a==b?1:Math.Abs((int)a-(int)b)==1?0:-2;
    /// <summary>The static ideological base of two profiles (−6 .. +4).</summary>
    public static int Base(Alignment a,Alignment b)
    {
        var power=a.Power.Length==0||b.Power.Length==0?0:a.Power==b.Power?(a.Power=="independent"?0:2):a.Power=="independent"||b.Power=="independent"?-1:-2;
        var unknown=a.Family==GovernmentFamily.Unknown||b.Family==GovernmentFamily.Unknown;
        return power+FamilyScore(a.Family,b.Family)+(unknown?0:StanceScore(a.Stance,b.Stance));
    }
    public static int Score(FactionTraits a,FactionTraits b)=>Base(Profile(a),Profile(b));
    /// <summary>The relation of a score (static base plus the dynamic part).</summary>
    public static Relation Of(double score,FactionWarOptions o)=>score>=o.AlliedAt-1e-9?Relation.Allied:score<=o.HostileAt+1e-9?Relation.Hostile:Relation.Neutral;
    /// <summary>The static relation (no dynamic part).</summary>
    public static Relation Of(FactionTraits a,FactionTraits b,FactionWarOptions o)=>Of(Score(a,b),o);
    public static Character CharacterOf(string ethos)=>ethos switch
    {
        "social" =>Character.Social,"auth" =>Character.Authoritarian,"corp" =>Character.Corporate,"crim" =>Character.Criminal,_ =>Character.Other,
    };
}
