using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed partial class OnlineGameService
{
    /// <summary>Its own budget: opening and saving the editor must not use up the sign-in attempts of a connect.</summary>
    private static readonly ConnectAdmission EditorGate = new() { AttemptLimit = 120 };

    /// <summary>The pilot editor (docs/v2/TEST-PILOT-EDITOR.md). The route keeps its first name for older launchers.</summary>
    public Task TestPilot() => Guard(async () =>
    {
        RequirePost();
        Host.RequirePilotEditor(ClientIP);   // before the credentials are looked at
        if (bodyBytes > 96 * 1024) throw new InvalidDataException("The pilot editor request is too large.");
        using var attempt = EditorGate.Begin(ClientIP);
        if (JsonNode.Parse(requestBody, documentOptions: new() { MaxDepth = 9 }) is not JsonObject input ||
            input.Any(p => p.Key is not ("email" or "password" or "action" or "query" or "version" or "changes")) ||
            input["email"] is not JsonValue mail || !mail.TryGetValue<string>(out var email) ||
            input["password"] is not JsonValue secret || !secret.TryGetValue<string>(out var password))
            throw new InvalidDataException("Invalid pilot editor request.");
        input.Remove("email");
        input.Remove("password");
        JsonNode response;
        try
        {
            response = await Host.TestPilotAsync(email, password, ClientIP, input);
            attempt.Succeeded();
        }
        catch (Exception error) when (LoginThrottle.IsFailedGuess(error))
        {
            attempt.AuthenticationFailed();
            throw;
        }
        await Send(response, 200);
    });
}
