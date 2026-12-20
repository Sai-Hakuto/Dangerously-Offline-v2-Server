namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>A factory by its number; with a name it is the first-use definition of that number.</summary>
public sealed record EdServerObjectFactory(ushort Identifier, string? DefinitionName = null);

/// <summary>One plain object of letter 17. Contract: docs/contracts/protocol/EdServerObjectCreateCodec.md.</summary>
public sealed record EdServerLeafObjectCreate(ulong ObjectReference, ulong ParentObjectReference, bool GoLiveWhenReady,
    EdServerObjectFactory Factory, ushort Version, IReadOnlyList<ulong> Dependencies, ulong? OwnerMachineReference = null);

/// <summary>Letter 17 for a plain object. Contract: docs/contracts/protocol/EdServerObjectCreateCodec.md.</summary>
public static class EdServerObjectCreateCodec
{
    public const byte LetterType = 17;
    public const int MaximumFactoryNameBytes = 128;
    public const int MaximumDependencies = 64;
    // The low 48 bits of -255: the wire value of the client root object.
    public const ulong ClientRootReference = 0xFFFFFFFFFF01;

    // Widths of the fixed fields, in wire order.
    private const int ReferenceBits = 48, VersionBits = 16, NameLengthBits = 32, CharacterBits = 8;
    // A factory number travels with a 4-bit exponent, the two counts with a 5-bit one.
    private const int FactoryExponentBits = 4, CountExponentBits = 5;
    // What a 4-bit exponent can name at most; 65 535 has no wire form.
    private const uint HighestFactoryNumber = 65534;
    // Local ceiling for the nested-object count, so that "too many" and "not implemented" stay two different answers.
    private const uint HighestNestedCount = 4096;
    private const char FirstNameCharacter = ' ', LastNameCharacter = '~';

    public static EdServerLeafObjectCreate ReadLeafBody(ReadOnlySpan<byte> source, ref int bitOffset)
    {
        var at = bitOffset;
        NeedRoom(source.Length, at, 2 * ReferenceBits + 1);
        var reference = NativeBitRow.Take(source, ref at, ReferenceBits);
        var parent = NativeBitRow.Take(source, ref at, ReferenceBits);
        var goLive = NativeBitRow.Take(source, ref at, 1) != 0;

        var factoryNumber = TakeCompact(source, ref at, FactoryExponentBits, HighestFactoryNumber);
        string? factoryName = null;
        if (factoryNumber == 0)
        {
            // Zero is not a factory: it announces that a number and its name follow.
            factoryNumber = TakeCompact(source, ref at, FactoryExponentBits, HighestFactoryNumber);
            if (factoryNumber == 0) throw new InvalidDataException("Factory zero is a reserved definition marker.");
            factoryName = TakeName(source, ref at);
        }

        NeedRoom(source.Length, at, VersionBits + 1);
        var version = (ushort)NativeBitRow.Take(source, ref at, VersionBits);
        if (NativeBitRow.Take(source, ref at, 1) != 0)
            throw new NotSupportedException("Cloned native object construction is not implemented.");

        var dependencies = new ulong[TakeCompact(source, ref at, CountExponentBits, MaximumDependencies)];
        NeedRoom(source.Length, at, (long)dependencies.Length * ReferenceBits);
        for (var i = 0; i < dependencies.Length; i++) dependencies[i] = NativeBitRow.Take(source, ref at, ReferenceBits);

        NeedRoom(source.Length, at, 1);
        ulong? owner = null;
        if (NativeBitRow.Take(source, ref at, 1) != 0)
        {
            NeedRoom(source.Length, at, ReferenceBits);
            owner = NativeBitRow.Take(source, ref at, ReferenceBits);
        }

        if (TakeCompact(source, ref at, CountExponentBits, HighestNestedCount) != 0)
            throw new NotSupportedException("Nested native object construction is not implemented.");

        var message = new EdServerLeafObjectCreate(reference, parent, goLive, new EdServerObjectFactory((ushort)factoryNumber, factoryName),
            version, Array.AsReadOnly(dependencies), owner);
        bitOffset = at;
        return message;
    }

    public static int GetLeafBodyBitLength(EdServerLeafObjectCreate message) => Measure(message, out _);

    public static void WriteLeafBody(Span<byte> destination, ref int bitOffset, EdServerLeafObjectCreate message)
    {
        var bits = Measure(message, out var dependencies);
        var at = bitOffset;
        NeedRoom(destination.Length, at, bits);

        NativeBitRow.Put(destination, ref at, message.ObjectReference, ReferenceBits);
        NativeBitRow.Put(destination, ref at, message.ParentObjectReference, ReferenceBits);
        NativeBitRow.Put(destination, ref at, message.GoLiveWhenReady ? 1UL : 0UL, 1);

        if (message.Factory.DefinitionName is { } name)
        {
            NativeBitRow.PutCompact(destination, ref at, 0, FactoryExponentBits);
            NativeBitRow.PutCompact(destination, ref at, message.Factory.Identifier, FactoryExponentBits);
            NativeBitRow.Put(destination, ref at, (ulong)name.Length, NameLengthBits);
            foreach (var character in name) NativeBitRow.Put(destination, ref at, character, CharacterBits);
        }
        else NativeBitRow.PutCompact(destination, ref at, message.Factory.Identifier, FactoryExponentBits);

        NativeBitRow.Put(destination, ref at, message.Version, VersionBits);
        NativeBitRow.Put(destination, ref at, 0, 1); // never a copy of an existing object
        NativeBitRow.PutCompact(destination, ref at, (uint)dependencies.Length, CountExponentBits);
        foreach (var dependency in dependencies) NativeBitRow.Put(destination, ref at, dependency, ReferenceBits);

        NativeBitRow.Put(destination, ref at, message.OwnerMachineReference.HasValue ? 1UL : 0UL, 1);
        if (message.OwnerMachineReference is { } owner) NativeBitRow.Put(destination, ref at, owner, ReferenceBits);
        NativeBitRow.PutCompact(destination, ref at, 0, CountExponentBits); // never nested objects
        bitOffset = at;
    }

    /// <summary>
    /// Checks a message and gives its size on the wire. The dependencies are taken once into <paramref name="dependencies"/>;
    /// the writer uses that copy, so a list that changes meanwhile cannot make size and content disagree.
    /// </summary>
    private static int Measure(EdServerLeafObjectCreate message, out ulong[] dependencies)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(message.Factory);
        ArgumentNullException.ThrowIfNull(message.Dependencies);
        dependencies = message.Dependencies.ToArray();

        NeedReference(message.ObjectReference);
        NeedReference(message.ParentObjectReference);
        if (message.OwnerMachineReference is { } owner) NeedReference(owner);

        var number = message.Factory.Identifier;
        if (number == 0 || number > HighestFactoryNumber) throw new ArgumentOutOfRangeException(nameof(message));
        var name = message.Factory.DefinitionName;
        if (name is not null && !IsWritableName(name))
            throw new ArgumentException("Unsupported bounded native factory name.", nameof(message));

        if (dependencies.Length > MaximumDependencies) throw new ArgumentOutOfRangeException(nameof(message));
        foreach (var dependency in dependencies) NeedReference(dependency);

        var bits = 2 * ReferenceBits + 1 + CompactBits(number, FactoryExponentBits);
        if (name is not null) bits += CompactBits(0, FactoryExponentBits) + NameLengthBits + CharacterBits * name.Length;
        bits += VersionBits + 1 + CompactBits((uint)dependencies.Length, CountExponentBits) + ReferenceBits * dependencies.Length;
        bits += 1 + (message.OwnerMachineReference.HasValue ? ReferenceBits : 0) + CompactBits(0, CountExponentBits);
        return bits;
    }

    private static bool IsWritableName(string name)
    {
        if (name.Length is 0 or > MaximumFactoryNameBytes) return false;
        foreach (var character in name)
            if (character is < FirstNameCharacter or > LastNameCharacter) return false;
        return true;
    }

    private static void NeedReference(ulong value)
    {
        if (value > NativeBitRow.WidestReference) throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static int CompactBits(uint value, int exponentWidth) => exponentWidth + NativeBitRow.CompactExponent(value);

    private static int TakeCompact(ReadOnlySpan<byte> source, ref int at, int exponentWidth, uint bound)
    {
        NeedRoom(source.Length, at, exponentWidth);
        var exponent = (int)NativeBitRow.Take(source, ref at, exponentWidth);
        NeedRoom(source.Length, at, exponent);
        // At most 2^32 - 2, held in 64 bits, so the comparison cannot wrap.
        var value = (1UL << exponent) + NativeBitRow.Take(source, ref at, exponent) - 1;
        if (value > bound) throw new InvalidDataException("Compressed native value exceeds the local bound.");
        return (int)value;
    }

    private static string TakeName(ReadOnlySpan<byte> source, ref int at)
    {
        NeedRoom(source.Length, at, NameLengthBits);
        var length = NativeBitRow.Take(source, ref at, NameLengthBits);
        if (length is 0 or > MaximumFactoryNameBytes) throw new InvalidDataException("Factory name exceeds the local bound.");
        NeedRoom(source.Length, at, (long)length * CharacterBits);
        Span<char> characters = stackalloc char[(int)length];
        for (var i = 0; i < characters.Length; i++)
        {
            var character = (char)NativeBitRow.Take(source, ref at, CharacterBits);
            if (character is < FirstNameCharacter or > LastNameCharacter) throw new InvalidDataException("Unsupported factory-name encoding.");
            characters[i] = character;
        }
        return new string(characters);
    }

    private static void NeedRoom(int byteLength, int at, long bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits))
            throw new InvalidDataException("Native object creation is truncated or has an invalid bit offset.");
    }
}
