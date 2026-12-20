using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The stable host's pinned starsystem documents (<see cref="PinnedStarsystems"/>, FACTION-COHERENCE.md): directory from the
/// constructor, else env EDO_PINNED_STARSYSTEMS; unset or "" disables pinning (the faction-index policy alone applies).
/// FAIL CLOSED: a configured directory that cannot be used never falls back to authored ids (they would differ from the ids the
/// client sees in the pinned document and would be written into reputation, vouchers and missions). While unavailable,
/// <see cref="Unavailable"/> is true: the catalog withholds documents and faction ids, the digest answers 204, combat and
/// reputation refuse with 409. A transient read failure is retried after <see cref="RetrySeconds"/>; invalid content (bad manifest,
/// hash mismatch, malformed document) is cached until restart. Dispatch is serialized by OfflineGameData, so no locking is needed.
/// </summary>
internal sealed class NativePinnedStarsystems
{
    internal const string Variable="EDO_PINNED_STARSYSTEMS";
    internal const long RetrySeconds=30;
    private readonly string? directory;
    private readonly Func<long> clock;
    private PinnedStarsystems? pins;
    private InvalidDataException? refused;
    private long nextAttempt=long.MinValue;
    private string? reported;
    internal int Loads{get;private set;}

    /// <param name="pinnedDirectory">Pinned-document directory; null reads EDO_PINNED_STARSYSTEMS, "" disables.</param>
    internal NativePinnedStarsystems(string? pinnedDirectory,Func<long> clock)
    {
        directory=pinnedDirectory??Environment.GetEnvironmentVariable(Variable);
        this.clock=clock;
    }

    internal bool Configured=>!string.IsNullOrWhiteSpace(directory);

    /// <summary>True while a configured pin directory cannot be used (faction ids must not be minted).</summary>
    internal bool Unavailable=>Configured&&Current is null;

    /// <summary>The loaded pins, or null when disabled or unavailable.</summary>
    internal PinnedStarsystems? Current
    {
        get
        {
            if(pins is not null||!Configured||refused is not null||clock()<nextAttempt)return pins;
            lock(loadGate)   // the terminal's crisis list reads this off the data gate; one load, whoever comes first
            {
            if(pins is not null||refused is not null||clock()<nextAttempt)return pins;
            Loads++;
            try{pins=PinnedStarsystems.Load(directory!);reported=null;}
            catch(InvalidDataException error)
            {refused=error;Report("error","Pinned starsystem documents are invalid; documents and faction ids are withheld until restart.",error);}
            catch(Exception error)when(error is ArgumentException or NotSupportedException)
            {refused=new InvalidDataException("Pinned starsystem directory is invalid.",error);Report("error","Pinned starsystem directory is invalid; documents and faction ids are withheld until restart.",error);}
            catch(Exception error)when(error is UnauthorizedAccessException or IOException)
            {nextAttempt=clock()+RetrySeconds;Report("error","Pinned starsystem documents could not be read; documents and faction ids are withheld (retried after a backoff).",error);}
            return pins;
            }
        }
    }
    private readonly object loadGate=new();

    /// <summary>The host's faction-id policy over <paramref name="index"/>; null while pins are configured but unavailable.</summary>
    internal FactionIdPolicy? Policy(FactionIndex? index)
    {
        if(!Configured)return new FactionIdPolicy(index,null);
        return Current?.Policy(index);
    }

    private void Report(string level,string message,Exception error)
    {
        if(reported==message+error.Message)return;
        reported=message+error.Message;
        OfflineDiagnostics.Current?.Write(level,"data.authority","starsystem.pinned",message,exception:error);
    }
}
