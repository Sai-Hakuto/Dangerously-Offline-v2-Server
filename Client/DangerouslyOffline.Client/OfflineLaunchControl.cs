namespace DangerouslyOffline.Client;

/// <summary>Owner-only redirected stdin lifetime. EOF also requests normal cleanup.</summary>
public static class OfflineLaunchControl
{
    public static async Task ListenAsync(TextReader input, Action<string> stop, CancellationToken cancellation)
    {
        var line = new System.Text.StringBuilder();
        var character = new char[1];
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var count = await input.ReadAsync(character.AsMemory(), cancellation);
                if (count == 0) { stop("launcher-disconnected"); return; }
                if (character[0] == '\r') continue;
                if (character[0] == '\n')
                {
                    stop(line.ToString() == "stop" ? "launcher-stop" : "invalid-launcher-command");
                    return;
                }
                if (line.Length >= 32) { stop("invalid-launcher-command"); return; }
                line.Append(character[0]);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (IOException) { stop("launcher-disconnected"); }
    }
}
