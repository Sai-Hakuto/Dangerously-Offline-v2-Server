using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core.Settings;

/// <summary>
/// The runtime tolerates malformed local overrides and falls back to defaults. An interactive edit
/// should instead fail before anything is staged. Use the gameplay readers without loading files or
/// changing the running policy. Null means no error. A refusal includes a valid example for the field.
/// </summary>
internal static class GameSettingInput
{
    internal static string? InvalidTextExample(string name, string text)
    {
        switch (name)
        {
            case LocalSessionWorkerSettings.TestDelayVariable:
                return LocalSessionWorkerSettings.ParseDelays(text).Count == 0 ? "80:200,84:100" : null;
            case NativeMissionTestMode.Variable:
                return NativeMissionTestMode.Parse(text) is null ? "on" : null;
            case NativeMissionCatalogue.Variable:
                NativeMissionCatalogue.Parse(text, out var valid);
                return valid ? null : "128666762:all";
            case NativeShadowBrokerSettings.Variable:
                return NativeShadowBrokerSettings.ValidInput(text) ? null : "u70=3,records=0";
            case NativeCarrierNpcTradeOptions.Variable:
                return NativeCarrierNpcTradeOptions.Parse(text) is null ? "buy=75,sell=125,visitors=4,services=480,vouchers=35" : null;
            case ThargoidEncounterTest.Variable:
            case NhssScenarioTest.Variable:
                // An explicit off suppresses the implicit war-mission fallback on a damaged megaship.
                return Off(text) || ThargoidEncounterTest.Group(text) is not null ? null : "scouts2+allies";
            case NativeSalvageFamily.SignalTestVariable:
                return Off(text) || NativeSalvageFamily.SignalTest(text) is not null ? null : "convoysaucer_unknownhuman_playerevent";
            case ThargoidScenarioTest.Variable:
                return Off(text) || ThargoidScenarioTest.Parse(text) is not null ? null : "installation:cyclops";
            case AxZoneTestPass.Variable:
                return Off(text) || AxZoneTestPass.Parse(text) is not null ? null : "1234:High";
            case NativeStationStateTest.Variable:
                return Off(text) || NativeStationStateTest.Parse(text) is not null ? null : "123:222:UnderAttack";
            case NativeThargoidWar.Variable when text.StartsWith(NativeThargoidWar.HerePrefix, StringComparison.OrdinalIgnoreCase):
                try { NativeThargoidWar.ParseHere(text[NativeThargoidWar.HerePrefix.Length..]); }
                catch (InvalidDataException) { return "here:Invasion/Burning"; }
                return null;
            case NativeHuntingGrounds.Variable:
                return Off(text) || NativeHuntingGrounds.ParseSeeds(text, warn: false) is not null ? null : "Sol,Achenar";
            case NativeThargoidEscalation.Variable:
                NativeThargoidEscalation.ParseSeeds(text, out var invalid);
                return invalid ? "Sol,Achenar" : null;
            default:
                return null;
        }
    }

    private static bool Off(string text) => text.ToLowerInvariant() is "0" or "false" or "off";
}
