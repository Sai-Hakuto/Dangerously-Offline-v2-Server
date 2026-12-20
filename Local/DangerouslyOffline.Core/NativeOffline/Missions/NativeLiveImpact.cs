namespace DangerouslyOffline.Core;

/// <summary>
/// The mission side of the live impact layer (online.economy.liveImpact, docs/ECONOMY-LIVE.md section 10): the one classification of a completed mission's effect on a faction.
/// The shown summary token and the level change come from the same result, so the two cannot disagree.
/// <list type="bullet">
/// <item>EVIDENCE (the owner's 58 mission completions and the mission corpus, aggregates): EP_up on gains; EP_down on the target of an assassination or a conflict massacre;
/// SP_up on an aid-worker passenger and a planetary rescue; Outbreak_down on a delivery into an Outbreak destination. No SP_down and no Boom token was ever seen.</item>
/// <item>INFERRED: only observed tokens are served, so smuggling into a faction shows EP_down (not an unobserved SP_down) and moves the levels as the owner directed.</item>
/// </list>
/// </summary>
internal static class NativeLiveImpact
{
    internal const string BoomEffect="Boom";
    /// <summary>The summary to serve, and the signed weights (per influence level) of the two sliders.</summary>
    internal readonly record struct Result((string Text,byte Type)? Summary,double Economy,double Security);
    internal static Result Classify(NativeMissionFamily family,NativeMission mission,ulong faction,bool down,(string Text,byte Type)? summary)
    {
        var against=family.ActsAgainst(mission,faction);
        if(against)summary=(NativeMissionServices.InteractionDown,(byte)4);
        var economy=summary?.Text switch{NativeMissionServices.InteractionUp=>1.0,NativeMissionServices.InteractionDown=>-1.0,_=>0.0};
        var security=summary?.Text==NativePassengerFamily.SecurityUp?1.0:0.0;
        // Illegal work (POLICY, owner direction) also costs its victim security, even where the mission shows no token (a salvage victim, EVIDENCE: influence down, no token).
        if(family.IllegalWork&&(down||against))security=-1;
        return new(summary,economy,security);
    }
}
