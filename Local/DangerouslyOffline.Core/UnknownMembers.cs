using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DangerouslyOffline.Core;

/// <summary>
/// Members of a stored object this version does not know (written by a newer one): read with the object and written back unchanged, so a version
/// change in either direction never thins out a save (owner decision 2026-12-22, docs/contracts/core-state/Models.md rule 4). The wrapper compares
/// equal to every other one: what this version cannot read never decides an equality in its logic.
/// </summary>
public readonly struct UnknownMembers : IEquatable<UnknownMembers>
{
    internal Dictionary<string, JsonElement>? Values { get; init; }
    public bool Equals(UnknownMembers other) => true;
    public override bool Equals(object? obj) => obj is UnknownMembers;
    public override int GetHashCode() => 0;
    public static bool operator ==(UnknownMembers left, UnknownMembers right) => true;
    public static bool operator !=(UnknownMembers left, UnknownMembers right) => false;

    // A class instance is changed in place, so its unknown members hang on the instance itself.
    private static readonly ConditionalWeakTable<object, Dictionary<string, JsonElement>> Held = new();
    // Nearly every save holds none: then no lookup per written object.
    private static volatile bool any;

    internal static Dictionary<string, JsonElement>? Of(object owner)
        => owner is StateRecord record ? record.Unknown.Values : any && Held.TryGetValue(owner, out var values) ? values : null;

    private static void Keep(object owner, Dictionary<string, JsonElement>? values)
    {
        if (owner is StateRecord record) { record.Unknown = new UnknownMembers { Values = values }; return; }
        if (values is null) { Held.Remove(owner); return; }
        any = true;
        Held.AddOrUpdate(owner, values);
    }

    /// <summary>For a hand-written copy of a stored class (a record's <c>with</c> needs none): <paramref name="copy"/> also gets the unknown members.</summary>
    internal static T Carry<T>(T? original, T copy) where T : class
    {
        if (original is not null && Of(original) is { } values) Keep(copy, values);
        return copy;
    }

    /// <summary>A whole second copy of a stored object, unknown members included: what a step restores after a fault.</summary>
    internal static T? Copy<T>(T? value) where T : class => value is null ? null : JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json), Wire.Json);

    /// <summary>
    /// The type-info modifier of <see cref="Wire.Json"/>. A type with <c>JsonUnmappedMemberHandling.Disallow</c> keeps refusing (such a save is
    /// refused whole and stays as it is); a type with its own extension data keeps that.
    /// </summary>
    internal static void AddTo(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || info.Type.IsValueType
            || info.UnmappedMemberHandling == System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            || info.Type.Assembly != typeof(UnknownMembers).Assembly && info.Type.Assembly != typeof(DangerouslyOffline.Client.LocalPaths).Assembly) return;
        foreach (var property in info.Properties) if (property.IsExtensionData) return;
        // The generic factory is the NativeAOT-safe one: the save module runs this as native code.
        info.Properties.Add(JsonMetadataServices.CreatePropertyInfo(info.Options, new JsonPropertyInfoValues<Dictionary<string, JsonElement>>
        {
            IsProperty = true, IsPublic = true, DeclaringType = info.Type, PropertyName = "UnknownMembers", IsExtensionData = true,
            Getter = Of, Setter = Keep!
        }));
    }
}

/// <summary>Base of the immutable records in a save: <c>with</c> copies the unknown members along with the rest.</summary>
public abstract record StateRecord
{
    internal UnknownMembers Unknown;
}
