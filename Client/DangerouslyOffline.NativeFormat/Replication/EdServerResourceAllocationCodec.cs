using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

public sealed record EdServerResourceAllocationRequest(uint Correlation, uint Scope, ulong Owner,
    string Label, IReadOnlyList<uint> Categories, uint Requested, uint Ceiling, bool FirstFlag, bool SecondFlag);
public readonly record struct EdServerResourceAllocationRenewal(uint Correlation, ulong Handle);
public readonly record struct EdServerResourceAllocationResult(uint Correlation, ulong Handle, uint Category);

/// <summary>
/// Current334925 ServerResourceAllocBridge only; this is not a ServerAdmin RPC.
/// 97D9E0 registers ten methods.65FF00 writes a4-bit compact /8-bit aligned
/// index;9382B0/985A00 establish request fields;984730 reads reply triples.
/// Object creation, authority, quota policy and session ownership are separate.
/// </summary>
public static class EdServerResourceAllocationCodec
{
    public const int RegisteredMethods = 10;
    public const int MaximumLabelBytes = 128, MaximumCategories = 32;
    public const byte RequestMethod = 0, RenewMethod = 3, ReleaseMethod = 4, ResultMethod = 6, TransferAcknowledgmentMethod = 7;

    public static EdServerCallEnvelope CreateRequest(ulong reference, EdServerResourceAllocationRequest request, bool alignedValues)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Label);
        ArgumentNullException.ThrowIfNull(request.Categories);
        if (request.Label.Length > MaximumLabelBytes || request.Label.Any(c => c is < ' ' or > '~'))
            throw new ArgumentException("Unsupported bounded allocation label.", nameof(request));
        if (request.Categories.Count > MaximumCategories) throw new ArgumentOutOfRangeException(nameof(request));
        var categories = request.Categories.ToArray();
        if (categories.Length > MaximumCategories) throw new ArgumentOutOfRangeException(nameof(request));
        using var bits = new Bits(alignedValues);
        bits.Method(RequestMethod);
        bits.Field(request.Correlation, 32); bits.Field(request.Scope, 32); bits.Field(request.Owner, 64);
        bits.Put((uint)request.Label.Length, 32);
        foreach (var c in request.Label) bits.Put(c, 8);
        bits.Align();
        bits.Compressed((uint)categories.Length);
        foreach (var category in categories) bits.Put(category, 32);
        bits.Align();
        bits.Field(request.Requested, 32); bits.Field(request.Ceiling, 32);
        bits.Field(request.FirstFlag ? 1UL : 0, 1); bits.Field(request.SecondFlag ? 1UL : 0, 1);
        return bits.Envelope(reference);
    }

    public static EdServerResourceAllocationRequest ReadRequest(EdServerCallEnvelope message, bool alignedValues)
    {
        using var bits = new Bits(message, alignedValues);
        bits.Expect(RequestMethod);
        var correlation = (uint)bits.Field(32); var scope = (uint)bits.Field(32); var owner = bits.Field(64);
        var length = bits.Take(32);
        if (length > MaximumLabelBytes) throw new InvalidDataException("Allocation label exceeds the local bound.");
        var label = new byte[(int)length];
        for (var i = 0; i < label.Length; i++)
        {
            label[i] = (byte)bits.Take(8);
            if (label[i] is < 32 or > 126) throw new InvalidDataException("Unsupported allocation label encoding.");
        }
        bits.Align();
        var count = bits.Compressed();
        if (count > MaximumCategories) throw new InvalidDataException("Allocation categories exceed the local bound.");
        var categories = new uint[count];
        for (var i = 0; i < categories.Length; i++) categories[i] = (uint)bits.Take(32);
        bits.Align();
        var requested = (uint)bits.Field(32); var ceiling = (uint)bits.Field(32);
        var first = bits.Field(1) != 0; var second = bits.Field(1) != 0;
        bits.End();
        return new(correlation, scope, owner, Encoding.ASCII.GetString(label), Array.AsReadOnly(categories), requested, ceiling, first, second);
    }

    public static EdServerCallEnvelope CreateRenewal(ulong reference, EdServerResourceAllocationRenewal renewal, bool alignedValues)
    {
        using var bits = new Bits(alignedValues); bits.Method(RenewMethod);
        bits.Field(renewal.Correlation, 32); bits.Field(renewal.Handle, 64); return bits.Envelope(reference);
    }
    public static EdServerResourceAllocationRenewal ReadRenewal(EdServerCallEnvelope message, bool alignedValues)
    {
        using var bits = new Bits(message, alignedValues); bits.Expect(RenewMethod);
        var result = new EdServerResourceAllocationRenewal((uint)bits.Field(32), bits.Field(64)); bits.End(); return result;
    }
    public static EdServerCallEnvelope CreateRelease(ulong reference, ulong handle, bool alignedValues)
    {
        using var bits = new Bits(alignedValues); bits.Method(ReleaseMethod); bits.Field(handle, 64); return bits.Envelope(reference);
    }
    public static ulong ReadRelease(EdServerCallEnvelope message, bool alignedValues)
    {
        using var bits = new Bits(message, alignedValues); bits.Expect(ReleaseMethod);
        var handle = bits.Field(64); bits.End(); return handle;
    }
    public static EdServerCallEnvelope CreateResult(ulong reference, EdServerResourceAllocationResult result, bool alignedValues)
    {
        using var bits = new Bits(alignedValues); bits.Method(ResultMethod);
        bits.Field(result.Correlation, 32); bits.Field(result.Handle, 64); bits.Field(result.Category, 32); return bits.Envelope(reference);
    }
    public static EdServerResourceAllocationResult ReadResult(EdServerCallEnvelope message, bool alignedValues)
    {
        using var bits = new Bits(message, alignedValues); bits.Expect(ResultMethod);
        var result = new EdServerResourceAllocationResult((uint)bits.Field(32), bits.Field(64), (uint)bits.Field(32)); bits.End(); return result;
    }
    public static EdServerCallEnvelope CreateTransferAcknowledgment(ulong reference, uint correlation, bool alignedValues)
    {
        using var bits = new Bits(alignedValues); bits.Method(TransferAcknowledgmentMethod); bits.Field(correlation, 32); return bits.Envelope(reference);
    }
    public static uint ReadTransferAcknowledgment(EdServerCallEnvelope message, bool alignedValues)
    {
        using var bits = new Bits(message, alignedValues); bits.Expect(TransferAcknowledgmentMethod);
        var result = (uint)bits.Field(32); bits.End(); return result;
    }

    private sealed class Bits : IDisposable
    {
        private readonly byte[] data;
        private readonly bool aligned, reading;
        private readonly int limit;
        private int position;
        internal Bits(bool aligned) { this.aligned = aligned; data = new byte[EdServerCallEnvelopeCodec.MaximumPayloadBits / 8]; limit = data.Length * 8; }
        internal Bits(EdServerCallEnvelope message, bool aligned)
        { ArgumentNullException.ThrowIfNull(message); this.aligned = aligned; reading = true; data = message.CopyPayload(); limit = message.PayloadBits; }
        internal void Method(byte value) => Put(value, aligned ? 8 : 4);
        internal void Expect(byte method)
        { if (Take(aligned ? 8 : 4) != method) throw new InvalidDataException("Unexpected ServerResourceAllocBridge method."); }
        internal void Field(ulong value, int width) { Put(value, width); Align(); }
        internal ulong Field(int width) { var value = Take(width); Align(); return value; }
        internal void Align()
        {
            if (!aligned) return;
            var width = (-position) & 7;
            //555950 advances past padding without interpreting its contents.
            if (reading) Take(width);
            else Put(0, width);
        }
        internal void Compressed(uint value)
        { var exponent = BitOperations.Log2(value + 1); Put((uint)exponent, 5); Put(value + 1UL - (1UL << exponent), exponent); }
        internal int Compressed()
        {
            var exponent = (int)Take(5); var value = (1UL << exponent) + Take(exponent) - 1;
            if (value > MaximumCategories) throw new InvalidDataException("Allocation category count exceeds the local bound.");
            return (int)value;
        }
        internal ulong Take(int width)
        {
            Require(width); ulong value = 0;
            for (var i = 0; i < width; i++, position++) value |= (ulong)((data[position / 8] >> (position & 7)) & 1) << i;
            return value;
        }
        internal void Put(ulong value, int width)
        {
            Require(width);
            for (var i = 0; i < width; i++, position++) if (((value >> i) & 1) != 0) data[position / 8] |= (byte)(1 << (position & 7));
        }
        private void Require(int width)
        { if (width < 0 || width > 64 || (long)position + width > limit) throw new InvalidDataException("Allocation payload is truncated or exceeds its bound."); }
        internal void End() { if (position != limit) throw new InvalidDataException("Unexpected trailing allocation payload bits."); }
        internal EdServerCallEnvelope Envelope(ulong reference) => new(reference, false, position, data.AsSpan(0, (position + 7) / 8));
        public void Dispose() => CryptographicOperations.ZeroMemory(data);
    }
}
