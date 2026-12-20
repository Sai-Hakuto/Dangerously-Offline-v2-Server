using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core;
using DangerouslyOffline.Core.Settings;

namespace DangerouslyOffline.Server;

public sealed partial class OnlineGameService
{
    // Deliberately independent of connect and admin. Browsing systems must not starve sign-in.
    // A click on each star requests fresh detail. Keep the normal failed-login backoff.
    private static readonly ConnectAdmission DirectorGate = new() { AttemptLimit = 120 };

    public Task Director() => Guard(async () =>
    {
        RequirePost();
        if (bodyBytes > 16 * 1024) throw new InvalidDataException("Scenario request too large.");
        using var attempt = DirectorGate.Begin(ClientIP);
        if (JsonNode.Parse(requestBody, documentOptions: new() { MaxDepth = 4, AllowDuplicateProperties = false }) is not JsonObject input ||
            input.Any(p => p.Key is not ("email" or "password" or "request")) ||
            input["email"] is not JsonValue mail || !mail.TryGetValue<string>(out var email) ||
            input["password"] is not JsonValue secret || !secret.TryGetValue<string>(out var password) ||
            input["request"] is not JsonObject request ||
            request.Any(p => p.Key is not ("action" or "system" or "kind" or "a" or "b" or "id" or "version" or "hours" or "commodity" or "market")
                || p.Value is JsonArray or JsonObject) ||
            request["action"] is not JsonValue value || !value.TryGetValue<string>(out var action) ||
            action is not ("map" or "detail" or "start" or "stop"))
            throw new InvalidDataException("Invalid director request.");

        input.Remove("request");
        JsonObject response;
        try
        {
            response = await Host.DirectorAsync(email, password, ClientIP, request);
            attempt.Succeeded();
        }
        catch (Exception error) when (LoginThrottle.IsFailedGuess(error) && error is not AdminDeniedException)
        {
            attempt.AuthenticationFailed();
            throw;
        }
        SetReplyHeader("Cache-Control", "no-store");
        await Send(response, 200);
    });
}
