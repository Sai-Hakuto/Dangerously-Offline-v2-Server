using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>Weekly memory only. Legacy saves with two named pilots deserialize with no pass history.</summary>
public sealed record NativePowerplayRace(int Tick) : StateRecord
{
    public ulong Passed {get;init;}
    public long LastMailAt {get;init;}
    public int SentToday {get;init;}
    internal const int StepSeconds=600, Opponents=200, SocialCount=40, MaxDaily=3;
    internal static bool Valid(NativePowerplayRace? race)=>race is null ||
        (race.Tick is >=0 and <1008 && race.Passed < (1UL<<SocialCount) &&
         race.LastMailAt>=0 && race.SentToday is >=0 and <=MaxDaily);
    internal static int TickAt(long now)=>(int)((now-NativePowerplayAssignments.TurnStart(now))/StepSeconds);

    internal enum Mood { Salty, Sport, Dry, Menacing, Bar, Flirt, Chaotic, Analyst }
    internal readonly record struct Pilot(int Slot,string Name,bool Female,Mood Temper,int Voice,int Pace,int Shift,int Offset)
    {
        // Work in alternating shifts. Count all active ten-minute intervals in closed form,
        // including time offline. A missed poll or a reload cannot change the result.
        internal long Score(int tick)
        {
            int period=Shift*2;
            int end=tick+Offset;
            int worked=end/period*Shift+Math.Min(end%period,Shift)-Math.Min(Offset,Shift);
            return (long)worked*Pace/10;
        }
    }

    // Fixed mixing instead of process-randomized string hashes. Identities and reputations
    // persist for each power. Week, pilot and shift change the pace independently of player gains.
    internal static uint Mix(uint value)
    {
        unchecked
        {
            value^=value>>16;value*=0x7feb352du;
            value^=value>>15;value*=0x846ca68bu;
            return value^(value>>16);
        }
    }
    private static readonly string[] Women="Mira Tessa Zoya Nell Iris Leila Cora Mae Anya Farah Hana Sora Elin Jules Nia Lina Asha Vera Jade Grace Mei Petra Esme Ines Ada Lyra Kira Rhea Uma Yara Noa Liv".Split(' ');
    private static readonly string[] Men="Tomas Arun Leo Felix Sami Diego Kai Jonas Omar Viktor Kenji Ravi Dax Mateo Emil Pavel Alec Theo Hugo Andre Idris Elias Anton Luis Remi Lars Marco Erik Otto Enzo Jin Quinn".Split(' ');
    private static readonly string[] Family=("Voss Vale Arden Rocha Varga Imani Okada Kovac Ward Chen Cruz Nyberg Novak Blake Mbeki Singh Park Mori Wells Frost Khalil Cole Santos Laurent Kim "+
        "Lind Reed Tan Meyer Sato Nash Yoon Velez Kamau Costa Roy Stone Bell Novakovic Shaw Rossi Haddad Ivanov Price Ahmed Saar Hansen Fischer Fox Byrne").Split(' ');

    internal static Pilot[] Roster(uint power,int turn)
    {
        var pilots=new Pilot[Opponents];
        uint seed=Mix(power);
        for(int i=0;i<pilots.Length;i++)
        {
            int family=i%Family.Length;
            uint identity=Mix(seed^(uint)i);
            bool female=(identity&1)==0;
            int given=((int)(Mix(unchecked(seed+(uint)family))%32)+i/Family.Length*9)%32;
            string name=(female?Women:Men)[given]+" "+Family[family];
            // Two coprime permutations distribute personalities across the field, including the leaders.
            int voice=(i*73+(int)(seed%Opponents))%Opponents;
            int ability=(i*89+(int)(seed>>8)%Opponents)%Opponents;
            var mood=(Mood)(voice<SocialCount?voice%8:(int)((identity>>8)%8));
            uint form=Mix(identity^Mix((uint)turn));
            int shift=9+(int)(identity%28);
            int pace=(5+ability*ability/16)*(80+(int)(form%41))/100;
            pilots[i]=new(i,name,female,mood,voice<SocialCount?voice:-1,pace,shift,(int)((form>>8)%(2*shift)));
        }
        return pilots;
    }

    internal readonly record struct Place(string Name,ulong Id,long Merits,bool Owner);
    internal static Place[] Standings(AccountState account,long now)
    {
        var ledger=account.NativePowerplay;
        var save=account.NativeSave!;
        ulong owner=save.Snapshot.CommanderNativeId;
        int turn=NativePowerplayAssignments.Turn(now),tick=TickAt(now);
        var rows=new List<Place>(Opponents+1);
        foreach(var rival in Roster(ledger.PowerId,turn))
        {
            uint id=1900010000u+(uint)rival.Slot;
            if(id==owner)id+=Opponents;
            rows.Add(new(rival.Name,id,rival.Score(tick),false));
        }
        rows.Add(new(save.Profile.Name,owner,ledger.Turn==turn?ledger.MeritsThisTurn:0,true));
        return rows.OrderByDescending(r=>r.Merits).ThenBy(r=>r.Owner).ThenBy(r=>r.Id).ToArray();
    }

    private static JsonObject FlightSuit(uint uid)=>new()
    {
        ["id"]=128937264,["name"]="FlightSuit",["uid"]=uid,["value"]=1000,["free"]=false,
        ["health"]=new JsonObject{["hull"]=1_000_000,["shield"]=0,["shieldup"]=false,["paintwork"]=0,
            ["integrity"]=0,["caustic"]=0,["scorch"]=0,["shielddamagetimer"]=0},
        ["on"]=true,["priority"]=1,["slotsConfig"]=new JsonObject(),["usedUniqueIds"]=new JsonArray(),
        ["class"]=1,["modifications"]=new JsonObject(),["fixedSlots"]=new JsonObject(),
        ["alive"]=null,["avatarXML"]=new JsonObject(),["modules"]=new JsonObject()
    };

    internal static JsonArray Board(AccountState account,long now,Func<uint,bool> served,NativePowerplayRanks.Table? ranks)
    {
        var result=new JsonArray();
        if(!NativeContentBuild.LawAndDisorder(account)||!NativePowerplayAssignments.Pledged(account,served))return result;
        var save=account.NativeSave!;
        foreach(var row in Standings(account,now).Take(10))
        {
            bool owner=row.Owner;
            int rank=owner?NativePowerplayRanks.Served(account,served,ranks):
                ranks is null?1:NativePowerplayRanks.Rank(ranks,8000+row.Merits);
            var suit=FlightSuit(owner?1u:(uint)row.Id);
            if(owner&&account.NativeProfile.OnFoot is {Suits.ValueKind:JsonValueKind.Array} foot)
            {
                var flight=foot.Suits.EnumerateArray().FirstOrDefault(x=>x.ValueKind==JsonValueKind.Object
                    &&x.TryGetProperty("name",out var name)&&name.ValueKind==JsonValueKind.String&&name.GetString()=="FlightSuit");
                if(flight.ValueKind==JsonValueKind.Object)
                {
                    suit=JsonNode.Parse(flight.GetRawText())!.AsObject();
                    suit["modules"]??=suit["slots"]?.DeepClone()??new JsonObject();
                    suit.Remove("slots");
                }
            }
            result.Add(new JsonObject{["commander"]=row.Name,["id"]=row.Id,["merits"]=row.Merits,
                ["rankPower"]=rank,["avatar"]=owner?save.Profile.Avatar:"",["suit"]=suit,
                ["avatarXML"]=owner?save.Profile.AvatarXml:""});
        }
        return result;
    }
}
