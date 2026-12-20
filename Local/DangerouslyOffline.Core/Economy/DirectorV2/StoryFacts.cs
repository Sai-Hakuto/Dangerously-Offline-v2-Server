namespace DangerouslyOffline.Core.Economy.DirectorV2;

// Source facts are already committed by a producer. They never grant cargo, money or faction control.
internal enum Beat
{
    Shortage, Surplus, Partial, Rationing, Restart, Supplied, Collapse, Recovered, Balanced, Unresolved,
    WarStarted, WarUpdate, Ceasefire, ControlChanged, FrontChanged, VoyageHeld, CargoArrived, GoalReached
}

internal sealed record Bulletin(string RootId, int Ordinal, long At, Beat Beat, string SystemName,
    string Venue, string Actor, string Other, string Goods, string GoodsRu, int Target, int Done,
    string Speaker, bool Female, string Character, int ScoreA=0, int ScoreB=0, bool Export=false);

internal sealed record Participant(string Name,bool Female,string Character);
internal sealed record MarketSite(ulong SystemId,string SystemName,ulong Market,string Venue,string Goods,
    string GoodsRu,bool Industrial,Participant Spokesperson);
internal sealed record CargoReceipt(string Id,string NeedId,ulong Market,string Goods,int Tonnes,bool Export);
internal sealed record MarketReading(long At,int Shortage,int Surplus,bool Halted,int Output,CargoReceipt? Receipt=null,
    string Trigger="market",int? StockDelta=null);
internal sealed record WarReading(string WarId,long At,ulong SystemId,string SystemName,string A,string B,int Fought,
    int WonA,int WonB,bool Ended,string PreviousController,string Controller,bool Observed=true);

internal enum ActionKind { Deliver, Collect, Extend, RestartLine, VerifyOutput, StandDown, Observe }
internal sealed record ActionBlock(ActionKind Kind,string NeedId,ulong Market,string Goods,int Remaining,long Until);
internal sealed record StoryChange(string RootId,int Ordinal,long At,string From,string Branch,string To,
    string Cause,int Target,int Before,int Done,Bulletin? News);
internal sealed record Article(Bulletin Bulletin,string Key,string English,string Russian);

// Bounded per local edition. Re-reading the same bulletin cannot change a voice or advance its memory.
internal static class Edition
{
    // One public update per thread per observation. Keep every input fact in the trace.
    internal static IEnumerable<StoryChange> Select(IEnumerable<StoryChange> changes)
    {
        foreach(var group in changes.Where(c=>c.News!=null).GroupBy(c=>c.RootId,StringComparer.Ordinal))
        {
            yield return group.OrderByDescending(c=>c.News!.Beat switch
            {
                Beat.ControlChanged or Beat.Recovered=>5,
                Beat.Collapse or Beat.Restart or Beat.Unresolved=>4,
                _=>1
            }).ThenByDescending(c=>c.Ordinal).First();
        }
    }

    internal static Article Publish(Bulletin item,List<string> recent)
    {
        var copy=StoryNews.Render(item,recent);
        recent.Add(copy.Key);
        if(recent.Count>16)recent.RemoveRange(0,recent.Count-16);
        return new(item,copy.Key,copy.English,copy.Russian);
    }
}
