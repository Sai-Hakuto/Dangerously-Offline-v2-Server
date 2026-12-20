namespace DangerouslyOffline.Core;

/// <summary>
/// Optional injection points for every source of nondeterminism on the replication path (<see cref="OfflineWorldAuthority"/>, its two
/// replication sessions and their applications). A null object, and every null member, keeps the default: random run ids and keys, the
/// system clocks, random sequence seeds. Used only by replay tools (testing_tools/sessions-diff); no host passes one.
/// The type lives outside NativeOffline/Sessions on purpose: it is part of the fixed surface that the code in that folder consumes.
/// </summary>
public sealed class OfflineWorldSeams
{
    /// <summary>The run id <see cref="OfflineGameData"/> gives the client (user/login); the sender of every client datagram. Default: 48 random bits.</summary>
    public ulong? ClientRunId { get; init; }
    /// <summary>The background simulation's variables (EDO_BGS, EDO_BGS_TICK, EDO_BGS_BACKGROUND, EDO_FACTION_WARS, EDO_FACTION_WARS_NAMED). Default: the process environment.</summary>
    public Func<string, string?>? BgsVariables { get; init; }
    /// <summary>Faction wars: the world build waits while this is true (as if the pack were not open yet). Default: never.</summary>
    public Func<bool>? FactionWarsHold { get; init; }
    /// <summary>Faction wars: how long the world build waits for the pack before it fails and is retried. Default: 30 minutes.</summary>
    public TimeSpan? FactionWarsPackWait { get; init; }
    /// <summary>Faction wars: the key the world build and the day tables are shared under (default: the workspace path). A test gives each session its own.</summary>
    public string? FactionWarsScope { get; init; }
    /// <summary>Server run ids of the primary (46001) and missions (46002) role. Default: random, distinct, not the client's.</summary>
    public ulong? PrimaryRunId { get; init; }
    public ulong? MissionsRunId { get; init; }
    /// <summary>The island and wake session ids the applications hand out. Default: random, distinct from the run ids.</summary>
    public ulong? IslandId { get; init; }
    public ulong? WakeId { get; init; }
    /// <summary>AES-256 keys (32 bytes, copied) of the two roles. Default: random.</summary>
    public byte[]? PrimaryKey { get; init; }
    public byte[]? MissionsKey { get; init; }
    /// <summary>The launch label of object-id blocks. Default: a new GUID ("N").</summary>
    public string? LaunchId { get; init; }
    /// <summary>The transport clock of both sessions: timestamps, UTC, the reliable outbox, the fragment inbox. Default: <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider? Clock { get; init; }
    /// <summary>The RPC12 server clock and the scenario clock, in milliseconds. Default: process uptime plus 24 h.</summary>
    public Func<ulong>? ServerClock { get; init; }
    /// <summary>Millisecond ticks of the docking authority and the resource-claim authorities. Default: <see cref="Environment.TickCount64"/>.</summary>
    public Func<long>? TickClock { get; init; }
    /// <summary>Wall clock of the operations catalogue reply (valid-until). Default: <see cref="DateTimeOffset.UtcNow"/>.</summary>
    public Func<DateTimeOffset>? UtcNow { get; init; }
    /// <summary>Seed (1..65535) of a session's local reliable sequence, drawn at the first SYNC and at every transport restart. Default: random.</summary>
    public Func<ushort>? SequenceSeed { get; init; }
    /// <summary>The reference price file of the shipyard (a paired mod bundle in tests). Default: <c>EDO_REFERENCE_PRICES</c>.</summary>
    public string? ReferencePrices { get; init; }
    /// <summary>The 4.5 security level file (NativeSecurityLevels, tests). Default: <c>EDO_SECURITY_LEVELS_337337</c>.</summary>
    public string? SecurityLevels { get; init; }
}
