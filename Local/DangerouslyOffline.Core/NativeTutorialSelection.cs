using DangerouslyOffline.Client;
using System.Globalization;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

// The request that sets an account's tutorial state. Unlike the stored profile it is closed: every member must be
// stated, and nothing unknown may be sent. The version is the inventory revision the sender last saw.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeTutorialUpdate
{
    public required string Version { get; init; }       public required NativeTutorialSelection NativeTutorial { get; init; }

    // Decides whether this request may be applied to the account and returns the profile to store. Applies nothing.
    public NativeTutorialProfile ValidateFor(AccountState account)
    {
        if (NativeTutorial is null || Version is null
            || !long.TryParse(Version, NumberStyles.None, CultureInfo.InvariantCulture, out var seen)
            || !string.Equals(seen.ToString(CultureInfo.InvariantCulture), Version, StringComparison.Ordinal))
            throw new InvalidDataException("A current inventory version string and explicit tutorial state are required.");
        var profile = NativeTutorial.ToProfile();
        if (seen != account.Commander.Revision) throw new InvalidDataException(AppText.Get("NativeTutorialSelection.Text382"));

        var save = account.NativeSave;
        if (!profile.HasChosenStarterPack)
        {
            if (save is not null) throw new InvalidDataException("An imported native commander cannot return to new-commander selection.");
            return profile;
        }
        if (save is null) throw new InvalidDataException("Import a complete native save with a selected vessel first.");
        // "Chosen" tells the game that this commander exists and has a ship: the save has to hold up as a whole.
        try { save.ValidateCurrent(account); }
        catch (Exception fault) when (fault is ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("The native commander or its selected vessel is inconsistent.");
        }
        return profile;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeTutorialSelection
{
    public required bool HasChosenStarterPack { get; init; }               // "this commander exists and has a ship"
    public required NativeTutorialSelectionProgress Flight { get; init; }  public required NativeTutorialSelectionProgress OnFoot { get; init; }

    // The part of a stored profile a request can state (the two "active" flags are not part of it).
    public static NativeTutorialSelection FromProfile(NativeTutorialProfile profile) => new()
    {
        HasChosenStarterPack = profile.HasChosenStarterPack,
        Flight = new NativeTutorialSelectionProgress { CurrentCheckpoint = profile.Flight.CurrentCheckpoint, Complete = profile.Flight.Complete },
        OnFoot = new NativeTutorialSelectionProgress { CurrentCheckpoint = profile.OnFoot.CurrentCheckpoint, Complete = profile.OnFoot.Complete }
    };

    // A fresh profile from this selection; a request cannot switch a tutorial to "active".
    internal NativeTutorialProfile ToProfile()
    {
        if (Flight is null || OnFoot is null) throw new InvalidDataException("Both tutorial progress records are required.");
        return new NativeTutorialProfile
        {
            HasChosenStarterPack = HasChosenStarterPack, FlightActive = false, OnFootActive = false,
            Flight = new NativeTutorialProgress { CurrentCheckpoint = Flight.CurrentCheckpoint, Complete = Flight.Complete },
            OnFoot = new NativeTutorialProgress { CurrentCheckpoint = OnFoot.CurrentCheckpoint, Complete = OnFoot.Complete }
        };
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeTutorialSelectionProgress
{
    public required uint CurrentCheckpoint { get; init; }                  public required bool Complete { get; init; }
}
