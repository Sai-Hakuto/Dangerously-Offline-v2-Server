namespace DangerouslyOffline.Core;

/// <summary>
/// Too many failed sign-ins: the sign-in is refused for <see cref="RetryAfterSeconds"/> without checking the password.
/// A <see cref="LocalSessionException"/>, so every existing caller still treats it as a refused sign-in; the game service answers 429.
/// </summary>
public sealed class LoginThrottledException(int retryAfterSeconds)
    : LocalSessionException("Too many failed sign-ins for this account. Try again in " + retryAfterSeconds + " s.")
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>A registration refused because the e-mail (<c>email_taken</c>) or the commander name (<c>name_taken</c>) is in use (409).</summary>
public sealed class RegistrationConflictException(string message, string code) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Failed sign-in counters beside the game server's per-IP admission (ConnectAdmission). Two layers:
/// <list type="bullet">
/// <item>Per (e-mail, client address): from the 5th consecutive failure a sign-in from that address waits 2, 4, 8 ... up to 300 s; a
/// success clears it. This is the real brake on guessing, and it cannot lock the owner out: a stranger who knows the owner's e-mail only
/// blocks the stranger's own address.</item>
/// <item>Per e-mail across all addresses, a loose backstop against distributed guessing: 50 failures within 10 minutes block that e-mail
/// for 60 s, then the count starts again.</item>
/// </list>
/// TRADE-OFF (docs/ONBOARDING.md, "Sign-in throttling"): the backstop restarts its window at each block, so someone with many
/// addresses (about 13, or one IPv6 /64 before grouping) could keep an e-mail blocked most of the time. Mitigations: IPv6 addresses
/// are grouped by /64 in the pair key, and an address that signed in successfully for this e-mail within <see cref="TrustWindow"/>
/// is exempt from the e-mail-wide backstop (it still has its own pair counter), so the owner's usual address stays reachable.
/// A single attacker address can never block anyone else. Keys are counted
/// whether or not the account exists, so nothing reveals which e-mails are registered. Both tables are bounded
/// (<see cref="MaximumEntries"/>): idle unblocked entries go first, then the oldest unblocked one; a currently blocked entry is never
/// evicted. When the table is full of blocked entries a new key is refused (fails closed) instead of lifting a block.
/// </summary>
public sealed class LoginThrottle(TimeProvider? clock = null)
{
    public const int FreeFailures = 4, MaximumEntries = 4096, EmailFailures = 50;
    public const long MaximumBlockSeconds = 300, EmailBlockSeconds = 60;
    private static readonly TimeSpan EmailWindow = TimeSpan.FromMinutes(10), Idle = TimeSpan.FromHours(1);
    /// <summary>How long a successful (e-mail, address) pair stays exempt from the e-mail-wide backstop.</summary>
    public static readonly TimeSpan TrustWindow = TimeSpan.FromDays(30);
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> pairs = new(StringComparer.Ordinal), emails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> trusted = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset WindowStart, BlockedUntil, LastSeen;
    }

    /// <summary>
    /// Whether a refused sign-in counts as a failed guess for the per-IP admission gate: a wrong password or refused account does; a
    /// throttled attempt (already refused without checking the password) does not, so retrying while throttled never blocks the IP.
    /// </summary>
    public static bool IsFailedGuess(Exception error) => error is LocalSessionException and not LoginThrottledException or UnauthorizedAccessException;

    private static string Pair(string email, string? client) => email + "\n" + Source(client);

    /// <summary>The address key: "local" when absent; an IPv6 address (not IPv4-mapped) grouped by its /64, since one host usually owns one.</summary>
    internal static string Source(string? client)
    {
        if (string.IsNullOrWhiteSpace(client)) return "local";
        var text = client.Trim();
        if (System.Net.IPAddress.TryParse(text, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            && !address.IsIPv4MappedToIPv6)
        {
            var bytes = address.GetAddressBytes();
            return "v6/" + Convert.ToHexString(bytes, 0, 8);
        }
        return text;
    }

    /// <summary>Throws <see cref="LoginThrottledException"/> while this e-mail from this address (or this e-mail everywhere) is blocked.</summary>
    public void Check(string email, string? client = null)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var pair = Pair(email, client);
            var exempt = trusted.TryGetValue(pair, out var since) && now - since < TrustWindow;
            var blockedUntil = new[] { Blocked(pairs, pair, now), exempt ? DateTimeOffset.MinValue : Blocked(emails, email, now) }.Max();
            if (blockedUntil > now) throw Throttled(blockedUntil - now);
        }
    }

    public void Failed(string email, string? client = null)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (Add(pairs, Pair(email, client), now) is { } pair)
            {
                pair.Failures = Math.Min(pair.Failures + 1, 16); pair.LastSeen = now;
                if (pair.Failures > FreeFailures)
                    pair.BlockedUntil = now + TimeSpan.FromSeconds(Math.Min(MaximumBlockSeconds, 1L << Math.Min(pair.Failures - FreeFailures, 9)));
            }
            if (Add(emails, email, now) is { } wide)
            {
                if (now - wide.WindowStart >= EmailWindow) { wide.WindowStart = now; wide.Failures = 0; }
                wide.Failures++; wide.LastSeen = now;
                if (wide.Failures >= EmailFailures) { wide.BlockedUntil = now + TimeSpan.FromSeconds(EmailBlockSeconds); wide.Failures = 0; wide.WindowStart = now; }
            }
        }
    }

    /// <summary>A successful sign-in clears this address's counter; the e-mail-wide backstop keeps counting other addresses.</summary>
    public void Succeeded(string email, string? client = null)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow(); var pair = Pair(email, client);
            pairs.Remove(pair);
            trusted[pair] = now;
            if (trusted.Count > MaximumEntries)
                foreach (var stale in trusted.OrderBy(p => p.Value).Take(trusted.Count - MaximumEntries).Select(p => p.Key).ToArray()) trusted.Remove(stale);
        }
    }

    private DateTimeOffset Blocked(Dictionary<string, Entry> table, string key, DateTimeOffset now)
    {
        if (table.TryGetValue(key, out var entry)) return entry.BlockedUntil;
        // Unknown key and no room without lifting a block: refuse (fails closed) until the earliest block ends.
        return table.Count >= MaximumEntries && !HasRoom(table, now) ? table.Values.Min(e => e.BlockedUntil) : DateTimeOffset.MinValue;
    }

    private static bool HasRoom(Dictionary<string, Entry> table, DateTimeOffset now) => table.Values.Any(e => e.BlockedUntil <= now);

    /// <summary>The entry for <paramref name="key"/>, making room by evicting unblocked entries only; null when every entry is blocked.</summary>
    private static Entry? Add(Dictionary<string, Entry> table, string key, DateTimeOffset now)
    {
        if (table.TryGetValue(key, out var existing)) return existing;
        if (table.Count >= MaximumEntries)
        {
            foreach (var idle in table.Where(p => p.Value.BlockedUntil <= now && now - p.Value.LastSeen >= Idle).Select(p => p.Key).ToArray()) table.Remove(idle);
            if (table.Count >= MaximumEntries)
            {
                var oldest = table.Where(p => p.Value.BlockedUntil <= now).OrderBy(p => p.Value.LastSeen).Select(p => p.Key).FirstOrDefault();
                if (oldest is null) return null; // all blocked: never lift a block to make room
                table.Remove(oldest);
            }
        }
        var entry = new Entry { WindowStart = now, LastSeen = now, BlockedUntil = DateTimeOffset.MinValue };
        table[key] = entry;
        return entry;
    }

    private static LoginThrottledException Throttled(TimeSpan wait) => new((int)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, MaximumBlockSeconds));
}
