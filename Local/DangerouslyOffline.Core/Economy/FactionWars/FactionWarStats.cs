namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>One war from its start to the end of its wind-down (the harness's stage table).</summary>
public sealed record WarRecord(ulong System,string Type,string A,string B,long Start,long End,int OpeningDays,int EscalationDays,WarOutcome Outcome,bool Hot,
    int GapAfterFirstEscalationDay,bool Strategic,bool Declared,bool Pack,bool Raid);

/// <summary>A fixed-bin histogram (default 0.01 wide, 0..10) for pay factors: quantiles without keeping every sample.</summary>
public sealed class Histogram(double width=0.01,int count=1000)
{
    private readonly long[] bins=new long[count];
    public long Count{get;private set;}
    public double Max{get;private set;}
    public void Add(double v)
    {
        if(!double.IsFinite(v))return;
        bins[Math.Clamp((int)Math.Round(v/width),0,bins.Length-1)]++;Count++;Max=Math.Max(Max,v);
    }
    public double Quantile(double q)
    {
        if(Count==0)return double.NaN;
        var target=(long)Math.Ceiling(q*Count);long seen=0;
        for(var i=0;i<bins.Length;i++){seen+=bins[i];if(seen>=Math.Max(1,target))return i*width;}
        return (bins.Length-1)*width;
    }
    public double Share(Func<double,bool> where)
    {
        if(Count==0)return double.NaN;
        long n=0;for(var i=0;i<bins.Length;i++)if(where(i*width))n+=bins[i];
        return n/(double)Count;
    }
}

/// <summary>What the model did, for the harness (no commander data): wars, footholds, occupation, pay samples, hook times.</summary>
public sealed class FactionWarStats
{
    /// <summary>Bound of every list here (coordinator A6): beyond it new entries are counted, not kept, so a long-running server cannot leak.</summary>
    public int MaximumEntries{get;set;}=100_000;
    public long Dropped{get;private set;}
    public List<WarRecord> Wars{get;}=[];
    public void AddWar(WarRecord r){if(Wars.Count<MaximumEntries)Wars.Add(r);else Dropped++;}
    public void AddFoothold((ulong,string,long,long,double,bool) f){if(Footholds.Count<MaximumEntries)Footholds.Add(f);else Dropped++;}
    public void AddRuinDays(long d){if(RuinDays.Count<MaximumEntries)RuinDays.Add(d);else Dropped++;}
    public void AddCalm(ulong system,(long Calm,long Campaign) v){if(CalmOne.Count<MaximumEntries||CalmOne.ContainsKey(system))CalmOne[system]=v;else Dropped++;}
    public int TriggerStarts,TriggerBlockedAllied,TriggerBlockedCooldown,Declared,DeclarationsRejected,StrategicStarts,StrategicAdopted,AlliedWarsStarted;
    public int FootholdsStarted,FootholdsArrived,FootholdsReached7,FootholdWars,FootholdsDropped,FootholdsClosedFull,Displacements;
    public int HandoversDropped;
    public int OccupationAssetsMoved,RetreatsVetoed,Handovers,FootholdNoTarget,FootholdStartFailed;
    /// <summary>6.10: systems ruined, recovered, recovered under another controller than the one that ruined them (liberated), days spent ruined.</summary>
    public int Ruins,Recoveries,Liberations;
    /// <summary>Q6 strategic arrivals recorded / handed over on Seed; Q7 wars forced at quiet anchors; Q8 campaigns refused by the daily cap.</summary>
    public int StrategicArrivals,ArrivalsHandedOver,AnchorForced,FootholdsCapped;
    /// <summary>Round 3 anchor rule for ground fights (FW-D42 Q1): ongoing wars turned into ground fights, incident wars declared, days an anchor found no candidate.</summary>
    public int AnchorIgnited,AnchorGroundDeclared,AnchorGroundNone,AnchorFallback,ExpansionTaxesKept;
    public long BoundPruned;
    /// <summary>Round 5: stories dropped because their war no longer existed; wars that started without a story (the story bound).</summary>
    public int StoriesPruned,StoriesSkipped;
    /// <summary>Target choice profile: systems shared with the target, foothold search.</summary>
    public double[] ChooseParts{get;}=new double[2];
    public readonly Dictionary<ulong,int> AnchorFallbackBy=new();
    public readonly Dictionary<ulong,int> AnchorNone=new();
    public readonly long[] AnchorWhy=new long[7];
    /// <summary>Harness diagnostics: days the occupation pushed each (system, faction), bounded.</summary>
    public readonly Dictionary<(ulong,string),int> Pushed=new();
    public void AddPushed(ulong system,string faction){var key=(system,faction);if(Pushed.TryGetValue(key,out var n))Pushed[key]=n+1;else if(Pushed.Count<MaximumEntries)Pushed[key]=1;}
    /// <summary>FW-D38..FW-D40: causes, incident and quiet starts, news events by kind, named commanders.</summary>
    public Dictionary<string,int> Causes{get;}=new(StringComparer.Ordinal);
    public Dictionary<string,int> News{get;}=new(StringComparer.Ordinal);
    public int IncidentStarts,QuietStarts,Heroes,NewsDropped;
    public List<long> RuinDays{get;}=[];
    public double OccupationInfluenceMoved,OccupationAtWarMoved;
    /// <summary>Pay factors by key "stage|side|kind" (side winner/loser/level, kind M or combined or foothold).</summary>
    public Dictionary<string,Histogram> Pay{get;}=new(StringComparer.Ordinal);
    /// <summary>Pilot pay share of the giver's daily income for a 50 MCr/day pilot, per war side and day.</summary>
    public Histogram PilotShare{get;}=new(0.05,4000);
    /// <summary>Foothold offers vs all war offers (the modelled offer stream: one offer per family and side and day).</summary>
    public long FootholdOffers,WarOffers;
    public long PolicyTicks;public double PolicyMilliseconds;
    public long Passes;public double PassMilliseconds;
    /// <summary>Daily pass time by part: income, governance and calm; strategic wars and campaigns; target choice.</summary>
    /// <summary>Daily pass profile: systems loop, credit + expire, calm and blocs, strategic wars, campaigns, target choice, anchors (50 ly), anchor ground rule.</summary>
    public double[] PassParts{get;}=new double[8];
    public List<(ulong System,string Outsider,long Tick,long Arrived,double Influence,bool War)> Footholds{get;}=[];
    /// <summary>Calm-1 systems (tick they reached calm 1) and the tick a foothold campaign first targeted them.</summary>
    public Dictionary<ulong,(long Calm,long Campaign)> CalmOne{get;}=new();
    /// <summary>Round 5: calm-1 marks that ended without a campaign because the system lost calm (system, calm tick, lost tick); bounded.</summary>
    public List<(ulong System,long Calm,long Lost)> CalmLost{get;}=[];
    public void AddCalmLost((ulong,long,long) v){if(CalmLost.Count<MaximumEntries)CalmLost.Add(v);else Dropped++;}
    /// <summary>
    /// Round 5 harness diagnostics (off unless set): for the current calm-1 mark of a system, the eligible outsiders when the mark began (not
    /// present, not allied to its bloc, with income, owning an asset within the foothold range / range + 10 ly / hostile only), and how far the
    /// foothold choice got for it within 90 days (bits: 1 near list, 2 allied only, 4 utility too low, 8 acceptable, 16 proposed, 32 capped,
    /// 64 outsider's 7-day limit, 128 target already taken).
    /// </summary>
    public bool TrackFootholds{get;set;}
    public Dictionary<ulong,(int Range,int Range10,int Hostile)> FootEligible{get;}=new();
    public Dictionary<ulong,int> FootFlags{get;}=new();
    /// <summary>The best foothold utility (and its threshold) an outsider computed for the mark (bits 256: bound-pruned, 512: treasury short).</summary>
    public Dictionary<ulong,(double Utility,double Threshold)> FootBest{get;}=new();
    /// <summary>Handover checks of strategic wars on Seed (expected vs seeded).</summary>
    public List<(ulong System,string A,string B,int Stage,int Fought,int WonA,int WonB,bool Matched)> HandoverChecks{get;}=[];
    public Histogram For(string key)=>Pay.TryGetValue(key,out var h)?h:Pay[key]=new();
}
