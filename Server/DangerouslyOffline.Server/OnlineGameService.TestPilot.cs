using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed partial class OnlineGameService
{
    public Task TestPilot() => Guard(async () =>
    {
        RequirePost();
        if (!Host.TestPilotEditorEnabled || !IPAddress.TryParse(ClientIP, out var peer) || !IPAddress.IsLoopback(peer))
            throw new UnauthorizedAccessException("This installation has no local test editor.");
        if (bodyBytes > 96 * 1024) throw new InvalidDataException("Test pilot request is too large.");
        using var attempt = AdminGate.Begin(ClientIP);
        if (JsonNode.Parse(requestBody, documentOptions: new() { MaxDepth = 9 }) is not JsonObject input ||
            input.Any(p => p.Key is not ("email" or "password" or "action" or "query" or "version" or "changes")) ||
            input["email"] is not JsonValue mail || !mail.TryGetValue<string>(out var email) ||
            input["password"] is not JsonValue secret || !secret.TryGetValue<string>(out var password))
            throw new InvalidDataException("Invalid local test pilot request.");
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
