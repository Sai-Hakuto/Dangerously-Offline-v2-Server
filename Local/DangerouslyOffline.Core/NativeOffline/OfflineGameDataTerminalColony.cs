namespace DangerouslyOffline.Core;

/// <summary>The terminal's colony tab on this session (TERMINAL-API.md section 17): the colonisation services and one store transaction per rename.</summary>
public sealed partial class OfflineGameData
{
    NativeColonisationServices? ITerminalSource.Colonisation=>colonisation;

    async Task<T> ITerminalSource.ReadColonyAsync<T>(Func<DatabaseState,T> read)
    {
        // Claim availability consults the same galaxy and market caches as native calls.
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try{return await store.Read(read).ConfigureAwait(false);}
        finally{calls.Release();}
    }

    /// <summary>Test seam: the colony layer's RPC67 answer for <paramref name="key"/> as the replication path would serve it (null: the colony layer has none).</summary>
    internal PostGenerationOverride? ColonyPostGenerationAnswer(ulong key)=>colonyPostGeneration.Wrap(null,()=>colonisation.Enabled,null)(key);

    /// <summary>
    /// A terminal colony call (the rename): under the call gate, so no game data call discards its staged announcement, inside one store transaction;
    /// after the call the cached colony sites are refreshed (the documents of a renamed facility's system are dropped) and systemDataChanged for the system the
    /// call changed (<see cref="NativeColonisationServices.Changed"/>) is staged, then sent after the commit, as a colonisation data call does. A throw writes
    /// nothing and announces nothing.
    /// </summary>
    async Task<T> ITerminalSource.ColonyAsync<T>(Func<DatabaseState,AccountState,T> call)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            starsystems.DiscardAnnouncements();
            colonisation.DiscardPushes();
            var result=await store.Update(state=>
            {
                var account=Account(state);
                colonisation.ClearChanged();   // what the last game data call changed is not this call's (an idempotent replay renames nothing)
                var value=call(state,account);
                ObserveColonies(account);
                if(colonisation.Changed is {} system)starsystems.AnnounceChanged(account,system);
                return value;
            }).ConfigureAwait(false);
            starsystems.FlushAnnouncements();
            colonisation.FlushPushes();
            return result;
        }
        catch{colonisation.DiscardPushes();throw;}
        finally{calls.Release();}
    }
}
