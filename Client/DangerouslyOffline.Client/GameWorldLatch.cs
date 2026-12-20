namespace DangerouslyOffline.Client;

/// <summary>
/// Whether the commander is in the game world, from the pinned native flow state machine the offline runtime samples once a second
/// (NativeGameProbe: current and target state names such as MainMenu, ContinueMenu, FailedToConnect, InGame). The in-game terminal opens
/// only while this says <see cref="InWorld"/> (owner report 2026-11-10: it opened in the main menu and on the loading screen).
/// <list type="bullet">
/// <item>In: both current and target are InGame (EVIDENCE: NativeGameProbe flow-state samples, the world load reaches the location and then a stable InGame).</item>
/// <item>Out: any stable state other than InGame, or a transition whose target is a front-end state (MainMenu, ContinueMenu,
/// FailedToConnect): leaving for the main menu closes the terminal at once.</item>
/// <item>Any other transition keeps the last value, so a short in-game transition does not flicker; MainMenu -> InGame (the loading
/// screen) stays out until the load completes.</item>
/// </list>
/// INFERENCE (not verified in game): which flow states, if any, the game passes through on a death, a respawn or a jump; with this rule a
/// stable non-InGame state hides the terminal until InGame is stable again.
/// </summary>
public sealed class GameWorldLatch
{
    public const int Unknown = -1, OutOfWorld = 0, InWorld = 1;
    public const string InGame = "InGame";
    private static readonly HashSet<string> FrontEnd = new(StringComparer.Ordinal) { "MainMenu", "ContinueMenu", "FailedToConnect" };
    private int state = Unknown;

    /// <summary><see cref="Unknown"/> until the first flow sample, then <see cref="OutOfWorld"/> or <see cref="InWorld"/>. Read from any thread.</summary>
    public int State => Volatile.Read(ref state);

    /// <summary>One flow sample (game thread). Returns the new state.</summary>
    public int Observe(string current, string target)
    {
        var next = State;
        if (current == InGame && target == InGame) next = InWorld;
        else if (current == target || FrontEnd.Contains(target)) next = OutOfWorld;
        else if (next == Unknown) next = OutOfWorld;
        Volatile.Write(ref state, next);
        return next;
    }
}
