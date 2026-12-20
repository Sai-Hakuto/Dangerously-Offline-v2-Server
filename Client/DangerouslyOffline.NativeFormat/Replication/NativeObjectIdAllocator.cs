namespace DangerouslyOffline.NativeFormat.Replication;

// Contract: docs/contracts/protocol/NativeObjectIdAllocator.md
//
// Hands out blocks of 4096 object identifiers to game sessions. One instance is one rising row of
// blocks shared by every session of a server process; a block is never returned or given twice.
// Rising order is this project's own choice; the three public numbers are facts of the game.
public sealed class NativeObjectIdAllocator
{
    public const ulong BlockSize = 4096;

    // Identifiers from here upwards are ordinary replicated objects for the game; below it they have
    // special local meanings. From ReservedStart upwards the game keeps the range for itself.
    public const ulong FirstReplicatedObjectBase = 0x200000000;
    public const ulong ReservedStart = 0xFFFFFFFF0000;

    private const int MaximumKeyLength = 128;

    private readonly object gate = new();
    private readonly Dictionary<string, ulong> blocksPerKey = new(StringComparer.Ordinal);
    private readonly ulong exclusiveLimit;
    private ulong nextBase;
    private ulong allocatedBlocks;

    public NativeObjectIdAllocator(ulong firstBase = BlockSize, ulong exclusiveLimit = ReservedStart)
    {
        if (firstBase == 0 || firstBase % BlockSize != 0 || firstBase >= ReservedStart)
        {
            throw new ArgumentOutOfRangeException(nameof(firstBase), firstBase,
                "The first block base must be a non-zero multiple of the block size below the reserved range.");
        }

        if (exclusiveLimit % BlockSize != 0 || exclusiveLimit > ReservedStart || exclusiveLimit <= firstBase)
        {
            throw new ArgumentOutOfRangeException(nameof(exclusiveLimit), exclusiveLimit,
                "The limit must be a multiple of the block size above the first base and not above the reserved range.");
        }

        nextBase = firstBase;
        this.exclusiveLimit = exclusiveLimit;
    }

    public ulong AllocatedBlockCount
    {
        get
        {
            lock (gate)
            {
                return allocatedBlocks;
            }
        }
    }

    public NativeObjectIdBlock AllocateBlock(string launchSessionKey)
    {
        ArgumentNullException.ThrowIfNull(launchSessionKey);
        if (!IsUsableKey(launchSessionKey))
        {
            throw new ArgumentException("A bounded local launch/session identifier is required.",
                nameof(launchSessionKey));
        }

        lock (gate)
        {
            // Both numbers are multiples of the block size, so "below the limit" means the block fits.
            if (nextBase >= exclusiveLimit)
            {
                throw new InvalidOperationException("The configured ordinary object-ID range is exhausted.");
            }

            blocksPerKey.TryGetValue(launchSessionKey, out ulong indexForKey);
            NativeObjectIdBlock block = new(nextBase, indexForKey);

            blocksPerKey[launchSessionKey] = indexForKey + 1;
            nextBase += BlockSize;
            allocatedBlocks++;
            return block;
        }
    }

    public NativeObjectIdBlock AllocateBlock(Guid launchId)
    {
        if (launchId == Guid.Empty)
        {
            throw new ArgumentException("The local launch identifier cannot be empty.", nameof(launchId));
        }

        return AllocateBlock(launchId.ToString("N"));
    }

    private static bool IsUsableKey(string key)
    {
        if (key.Length > MaximumKeyLength || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (char c in key)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>One block of identifiers: its first identifier and how many blocks the same key had before it.</summary>
public readonly record struct NativeObjectIdBlock(ulong Base, ulong SessionBlockIndex)
{
    public ulong Count => NativeObjectIdAllocator.BlockSize;

    public ulong Last => checked(Base + NativeObjectIdAllocator.BlockSize) - 1;
}
