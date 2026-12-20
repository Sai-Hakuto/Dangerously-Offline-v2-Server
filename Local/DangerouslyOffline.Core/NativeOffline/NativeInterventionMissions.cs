using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The mission side of commander interventions (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md 4.3 and 5.4; off: this object does not exist and every board is as
/// before). Lists the interventions a board may offer for, keeps the held cap (T7), stages the turn-ins of a mission call (dropped when the store retries the call) and
/// writes the failure notes of failed or abandoned intervention missions on the account on every failure path, the death paths included (T8). Every point reaches the
/// records through NativeBgsServices, the only writer.
/// </summary>
internal sealed class NativeInterventionMissions(NativeBgsServices bgs)
{
    internal const int MaximumFailureNotes=64,MaximumQueued=64;
    private readonly Lock gate=new();
    private readonly List<(string Key,string Id,int Points)> queued=[];
    /// <summary>Asks the host to load a cold target's pack data off the store (T13); null: nothing warms (tests).</summary>
    internal Action<ulong>? Warm{get;init;}
    internal NativeBgsServices Bgs=>bgs;
    /// <summary>EDO_INTERVENTION was switched on at startup (set by the host): the world-less failure paths (death, lost hold) write failure notes only then.</summary>
    internal static volatile bool Enabled;

    /// <summary>The opaque commander key of an account (FW-D46/D50 rule): a digest, never the account id or a name.</summary>
    internal static string Key(string accountId)=>"c"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("edo-iv-commander|"+accountId)))[..16];

    /// <summary>The interventions whose offers boards in <paramref name="source"/> carry (active or ready, plain BGS), in id order.</summary>
    internal IReadOnlyList<InterventionRecord> Running(ulong source)=>bgs.InterventionRecords()
        .Where(r=>InterventionModel.Listed(r)&&r.Backend==InterventionModel.BgsBackend&&r.Source==(source&FactionIdentity.SystemMask)).OrderBy(r=>r.Id,StringComparer.Ordinal).ToArray();
    /// <summary>An intervention offer is listed (T11).</summary>
    internal bool Listed(string id)=>bgs.InterventionListed(id);
    /// <summary>The intervention missions a commander holds that have not failed.</summary>
    internal static int Held(AccountState account)=>account.NativeMissions.Active.Count(mission=>mission.Offer.Intervention is not null&&!NativeMissionFailureChain.Done(mission));
    /// <summary>T7: at <see cref="InterventionModel.HeldCap"/> held missions no intervention offer is placed, listed or accepted.</summary>
    internal static bool HeldCapReached(AccountState account)=>Held(account)>=InterventionModel.HeldCap;
    /// <summary>The source tick an intervention's window ends at, as Unix seconds (the offers' deadline bound).</summary>
    internal long UntilUnix(InterventionRecord record)=>BgsModel.TickUnix(record.Source,record.Until,bgs.Options);

    /// <summary>A forward turn-in inside the mission transaction: 1 point, 2 for a +++++ option (<paramref name="influence"/> the option's influence). Counted by <see cref="Drain"/>.</summary>
    internal void HandedIn(string accountId,NativeMissionOffer offer,double influence)
    {
        if(offer.Intervention is not {Length:>0} id)return;
        var points=InterventionModel.Points(NativeBgsServices.Levels(influence));
        lock(gate)if(queued.Count<MaximumQueued)queued.Add((Key(accountId),id,points));
    }
    /// <summary>A retried store attempt drops what the failed one staged.</summary>
    internal void Discard(){lock(gate)queued.Clear();}
    /// <summary>The end of the mission transaction: the staged turn-ins and the account's failure notes are counted (a throwing call discards the state; the queue is emptied either way).</summary>
    internal void Drain(DatabaseState state,string accountId)
    {
        (string Key,string Id,int Points)[] items;
        lock(gate){items=queued.ToArray();queued.Clear();}
        foreach(var (key,id,points) in items)bgs.Support(state,key,id,points);
        if(state.Accounts.TryGetValue(accountId,out var account))DrainFailures(state,account);
    }
    /// <summary>The account's failure notes (written by any failure path) are counted once and cleared.</summary>
    internal void DrainFailures(DatabaseState state,AccountState account)
    {
        if(account.NativeMissions.InterventionFailures is not {Count:>0} notes)return;
        account.NativeMissions.InterventionFailures=null;
        var key=Key(account.Id);
        foreach(var note in notes)bgs.Fail(state,key,note.Intervention);
    }
    /// <summary>
    /// A failed or abandoned intervention mission (the mission penalty, every path: the client's fail or abandon, the expiry sweep, a death, a lost hold): its failure point
    /// is noted on the account, once per mission id, for the next write that holds the world state (spec 5.4, T8). Bounded.
    /// </summary>
    internal static void Note(AccountState account,NativeMission mission)
    {
        if(mission.Offer.Intervention is not {Length:>0} id)return;
        var notes=account.NativeMissions.InterventionFailures??=[];
        if(notes.Count>=MaximumFailureNotes||notes.Any(note=>note.Mission==mission.MissionId))return;
        notes.Add(new(){Intervention=id,Mission=mission.MissionId});
    }
}
