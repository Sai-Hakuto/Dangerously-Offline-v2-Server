namespace DangerouslyOffline.Core;

/// <summary>
/// Commander notoriety (CMB-04). The client reads it from the savegame member commander.notoriety
/// (<see cref="NativeFullSavegameDocument"/>), stored in <see cref="NativeFullSavegameProfile.Notoriety"/>; the Statistics panel shows
/// Crime/Notoriety. Rules and evidence: testing_tools/living-world/backend/COMBAT-ROUTES.md, section "Notoriety".
/// <para>POLICY (public game rules): each newly recorded clean murder (crime/commit murder or onFoot_murder with a recordFactionId that
/// resolves to a jurisdiction) adds its qty, up to <see cref="Maximum"/>; one point decays per <see cref="DecaySeconds"/> of played time.</para>
/// <para>POLICY (online time): played time is the Statistics ledger's Exploration/Time_Played (dispatch gaps up to 600 s count, so a game
/// left closed does not decay notoriety). Its in-memory part (at most 300 s) is not yet in the ledger, so decay can lag by that much.</para>
/// <para>Storage: the stored value is the count at the decay mark <see cref="NativeCombatLedger.NotorietyPlayedAt"/>; the served value is
/// <see cref="Effective(AccountState)"/>. Older state has no mark (null): the stored value is served unchanged until the next murder.</para>
/// </summary>
internal static class NativeNotoriety
{
    internal const int Maximum=10;
    internal const long DecaySeconds=2*60*60;
    internal const string PlayedKey="Exploration/Time_Played";

    /// <summary>Played seconds so far (0 without a statistics ledger).</summary>
    internal static long Played(AccountState account)=>(long)Math.Floor(account.NativeStatistics?.Get(PlayedKey)??0);

    /// <summary>Pure: the stored count less one per whole decay period played since the mark; never below 0.</summary>
    internal static int Effective(int stored,long? mark,long played)
    {
        if(stored<=0)return 0;
        var capped=Math.Min(stored,Maximum); // an imported count above the cap decays from the cap, not from the raw value
        if(mark is not {} since||played<=since)return capped;
        var periods=(played-since)/DecaySeconds;
        return periods>=capped?0:capped-(int)periods;
    }

    internal static int Effective(AccountState account)=>account.NativeSave is {} save
        ?Effective(save.Profile.Notoriety,account.NativeCombat.NotorietyPlayedAt,Played(account)):0;

    /// <summary>
    /// Lowers notoriety by <paramref name="points"/> (the lawyer's reduction, CONCEPT.md 6; ported verbatim from development), never below 0.
    /// Like <see cref="Murder"/> the stored count is rebased to the decayed value and the mark advances by the whole periods already decayed, so the
    /// partial period in progress is kept; at 0 the mark restarts now.
    /// </summary>
    internal static void Reduce(AccountState account,int points)
    {
        if(points<=0||account.NativeSave is not {} save)return;
        var ledger=account.NativeCombat;var played=Played(account);var stored=save.Profile.Notoriety;
        var current=Effective(stored,ledger.NotorietyPlayedAt,played);
        var next=Math.Max(0,current-points);
        if(next==0||ledger.NotorietyPlayedAt is not {} since||played<since)ledger.NotorietyPlayedAt=played;
        else ledger.NotorietyPlayedAt=since+(long)(Math.Min(stored,Maximum)-current)*DecaySeconds;
        if(next!=stored)account.NativeSave=save with{Profile=save.Profile with{Notoriety=next}};
    }

    /// <summary>After a save import (which resets the combat ledger): a nonzero imported count starts decaying from now.</summary>
    internal static void Imported(AccountState account)
    {
        if(account.NativeSave is {Profile.Notoriety:>0}&&account.NativeCombat.NotorietyPlayedAt is null)account.NativeCombat.NotorietyPlayedAt=Played(account);
    }

    /// <summary>
    /// Records <paramref name="murders"/> new clean murders: the decayed count plus the murders, capped at <see cref="Maximum"/>. A count that
    /// had decayed to 0 restarts its mark now; otherwise the mark advances by the whole periods already decayed, so the partial period is kept
    /// and repeated murders never freeze decay.
    /// </summary>
    internal static void Murder(AccountState account,long murders)
    {
        if(murders<=0||account.NativeSave is not {} save)return;
        var ledger=account.NativeCombat;var played=Played(account);var stored=save.Profile.Notoriety;
        var current=Effective(stored,ledger.NotorietyPlayedAt,played);
        long mark;
        if(current==0||ledger.NotorietyPlayedAt is not {} since||played<since)mark=played;
        else mark=since+(long)(Math.Min(stored,Maximum)-current)*DecaySeconds;
        var next=(int)Math.Min(Maximum,current+murders);
        ledger.NotorietyPlayedAt=mark;
        if(next!=stored)account.NativeSave=save with{Profile=save.Profile with{Notoriety=next}};
    }
}
