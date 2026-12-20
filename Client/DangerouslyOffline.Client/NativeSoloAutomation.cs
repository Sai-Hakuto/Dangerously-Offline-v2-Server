using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Client;

// The command document a test driver drops for the runtime. Any member outside this list is an error.
[JsonUnmappedMemberHandling(
    JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeSoloAutomationRequest(
    int Schema,
    string CommandId,
    string Action,
    DateTimeOffset ExpiresAtUtc,
    int Attempts);

[JsonSerializable(
    typeof(NativeSoloAutomationRequest))]
public partial class NativeSoloAutomationJson
    : JsonSerializerContext;

// Intent holder for "walk the menus into SOLO". It says which menu action is wanted and whether a failed
// connection may be acknowledged; the caller decides whether the game is ready and presses the buttons.
// Not synchronised: one instance, one thread.
public sealed class NativeSoloAutomation {
    private const int LargestDocument = 2048;
    private const int LargestHistory = 128;
    private const int MostAttempts = 3;
    private static readonly TimeSpan LongestLife = TimeSpan.FromMinutes(10);

    private const string MainMenuState = "MainMenu";
    private const string ContinueState = "ContinueMenu";
    private const string FailedState = "FailedToConnect";
    private const string ContinueAction = "ContinueMenu";
    private const string SoloAction = "SetupPlaySolo";

    private readonly HashSet<string> accepted = new(StringComparer.Ordinal);
    private NativeSoloAutomationRequest? command;
    private int soloStarts;
    private bool continueDone;
    private bool soloPending;
    private bool failureSeen;

    public string CommandId => command?.CommandId ?? "";

    public int AttemptsIssued {
        get => soloStarts;
        private set => soloStarts = value;
    }

    public bool IsActive(DateTimeOffset now) => command is { } running && now < running.ExpiresAtUtc;

    // Validates a command document. True when it became the active command, false for a replayed id.
    public bool Arm(ReadOnlySpan<byte> document, DateTimeOffset now) {
        if (document.Length is 0 or > LargestDocument) throw new InvalidDataException("Invalid native SOLO command size.");
        var commandShape = NativeSoloAutomationJson.Default.NativeSoloAutomationRequest;
        var request = JsonSerializer.Deserialize(document, commandShape);
        if (request is null) throw new InvalidDataException("Missing native SOLO command.");
        if (!Acceptable(request, now)) throw new InvalidDataException("Invalid or expired native SOLO command.");
        if (accepted.Contains(request.CommandId)) return false;
        if (accepted.Count >= LargestHistory) throw new InvalidDataException("Native SOLO command limit reached for this process.");
        accepted.Add(request.CommandId);
        command = request;
        soloStarts = 0;
        continueDone = soloPending = failureSeen = false;
        return true;
    }

    // The menu action to issue now, or null. Asking does not change anything.
    public string? WantedAction(string current, string target, DateTimeOffset now) {
        if (!IsActive(now) || current != target || soloPending || soloStarts >= command!.Attempts) return null;
        return current switch {
            MainMenuState when !continueDone => ContinueAction,
            ContinueState => SoloAction,
            _ => null
        };
    }

    public bool CanAcknowledgeDisconnect(string current, string target, DateTimeOffset now) {
        return IsActive(now) && !failureSeen && current == FailedState && target == current;
    }

    public void AcknowledgedDisconnect() {
        failureSeen = true;
        if (command is null || soloStarts >= command.Attempts) return;
        // Attempts remain: the walk begins again at the main menu.
        soloPending = false;
        continueDone = false;
    }

    // Records that the caller performed an action returned by WantedAction.
    public void Issued(string action) {
        switch (action) {
            case ContinueAction:
                continueDone = true;
                return;
            case SoloAction:
                soloStarts++;
                soloPending = true;
                continueDone = false;
                failureSeen = false;
                return;
            default:
                throw new ArgumentException("Unknown native SOLO action.", nameof(action));
        }
    }

    private static bool Acceptable(NativeSoloAutomationRequest request, DateTimeOffset now)
        => request.Schema == 1
           && request.Action == "enter-solo"
           && request.CommandId is { Length: 32 } id && Guid.TryParseExact(id, "N", out _)
           && request.Attempts is >= 1 and <= MostAttempts
           && request.ExpiresAtUtc > now
           && request.ExpiresAtUtc <= now + LongestLife;
}
