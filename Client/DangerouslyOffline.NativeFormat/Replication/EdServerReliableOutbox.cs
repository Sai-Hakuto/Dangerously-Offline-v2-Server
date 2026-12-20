using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

public enum EdServerReliableOutboxState { Active, Expired, RetryLimitExceeded, ClockRollback, Revoked }

/// <summary>
/// How much of one datagram is left for a reliable letter: the datagram size the owner sends and the bytes the owner
/// writes in front of the letter. Contract: docs/contracts/protocol/EdServerReliableOutbox.md (rules 1 to 4).
/// </summary>
public readonly record struct EdServerReliableFrameBudget
{
    public int MaximumDatagramBytes { get; }
    public int PrefixBytes { get; }

    // Header (8) and checksum (2) of a datagram, EdServerDatagramCodec.
    private const int DatagramEnvelopeBytes = 10;
    private const int LargestDatagramBytes = 65507;

    public int MaximumLetterPayloadBytes => MaximumDatagramBytes - DatagramEnvelopeBytes - PrefixBytes;

    public EdServerReliableFrameBudget(int maximumDatagramBytes, int prefixBytes)
    {
        if (maximumDatagramBytes < 1 || maximumDatagramBytes > LargestDatagramBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumDatagramBytes));
        // At least one letter byte has to remain; the sum is widened so that a huge prefix is a refusal.
        if (prefixBytes < 1 || (long)prefixBytes + DatagramEnvelopeBytes >= maximumDatagramBytes)
            throw new ArgumentOutOfRangeException(nameof(prefixBytes));
        MaximumDatagramBytes = maximumDatagramBytes;
        PrefixBytes = prefixBytes;
    }
}

/// <summary>
/// One send of one reliable letter: its sequence, which send this is, and a copy of the letter bytes that belongs
/// to whoever received the snapshot. Not thread-safe. Contract rules 5 to 8.
/// </summary>
public sealed class EdServerReliableTransmission : IDisposable
{
    private readonly byte[] letter;
    private bool wiped;

    internal EdServerReliableTransmission(ushort sequence, int attempt, ReadOnlySpan<byte> letterBytes)
    {
        Sequence = sequence;
        Attempt = attempt;
        PayloadLength = letterBytes.Length;
        letter = letterBytes.ToArray();
    }

    public ushort Sequence { get; }

    public int Attempt { get; }

    public int PayloadLength { get; }

    public byte[] CopyPayload()
    {
        ObjectDisposedException.ThrowIf(wiped, this);
        return letter.AsSpan().ToArray();
    }

    public void CopyPayloadTo(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(wiped, this);
        if (destination.Length < letter.Length)
            throw new ArgumentException("Destination is too short.", nameof(destination));
        letter.CopyTo(destination);
    }

    public void Dispose()
    {
        if (wiped) return;
        CryptographicOperations.ZeroMemory(letter);
        wiped = true;
    }
}

/// <summary>
/// The sender's bookkeeping of the reliable stream of one connection: it numbers letters, keeps a copy of each until
/// the peer acknowledged it, says which are due to be sent again and closes for good when delivery failed.
/// It sends nothing and starts nothing; the only clock is the TimeProvider of the constructor, read once per call.
/// In the game executable the cumulative coverage and the selective mask of an ACK are read at 0x4C1A6DC and
/// 0x4C3E5F2. Contract: docs/contracts/protocol/EdServerReliableOutbox.md.
/// </summary>
public sealed class EdServerReliableOutbox : IDisposable
{
    public const int DefaultCapacity = 16;
    public const int HardMaximumCapacity = 32;

    // Sequences run 1 to 65 535 and then 1 again, so there are 65 535 of them.
    private const int SequenceCount = 65535;
    private const int MaskBits = 10, HighestMask = (1 << MaskBits) - 1, HighestAllowance = 63;
    // Mask bit i names the sequence i + 2 steps after the acknowledged one.
    private const int FirstMaskStep = 2;
    private const int HighestAttemptLimit = 1000;

    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly TimeSpan retryInterval;
    private readonly TimeSpan maximumLifetime;
    private readonly int maximumAttempts;

    // One entry per unacknowledged letter, under its sequence. The name and the entry's Payload property are
    // an interface fact of the contract: the wiping tests look at these buffers.
    private readonly Dictionary<ushort, Waiting> _pending = [];
    private EdServerReliableOutboxState state = EdServerReliableOutboxState.Active;
    private ushort newestSent;
    private ushort cumulative;
    private long lastReading;

    public int Capacity { get; }

    public EdServerReliableFrameBudget FrameBudget { get; }

    public EdServerReliableOutboxState State
    {
        get { lock (gate) return state; }
    }

    public int PendingCount
    {
        get { lock (gate) return _pending.Count; }
    }

    public ushort LastSentSequence
    {
        get { lock (gate) return newestSent; }
    }

    public ushort LastAcknowledgedSequence
    {
        get { lock (gate) return cumulative; }
    }

    public EdServerReliableOutbox(ushort lastAcknowledgedSequence, EdServerReliableFrameBudget frameBudget,
        TimeSpan retryInterval, TimeSpan maximumLifetime, int maximumAttempts,
        TimeProvider? timeProvider = null, int capacity = DefaultCapacity)
    {
        if (lastAcknowledgedSequence == 0)
            throw new ArgumentOutOfRangeException(nameof(lastAcknowledgedSequence));
        if (frameBudget.MaximumLetterPayloadBytes < 1 || frameBudget.PrefixBytes < 1)
            throw new ArgumentException("An explicit valid mode-3 frame budget is required.", nameof(frameBudget));
        if (capacity < 1 || capacity > HardMaximumCapacity)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        if (retryInterval <= TimeSpan.Zero || retryInterval == TimeSpan.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(retryInterval));
        if (maximumLifetime < retryInterval || maximumLifetime == TimeSpan.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maximumLifetime));
        if (maximumAttempts < 1 || maximumAttempts > HighestAttemptLimit)
            throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        var provider = timeProvider ?? TimeProvider.System;
        if (provider.TimestampFrequency <= 0)
            throw new ArgumentException("A monotonic timestamp provider is required.", nameof(timeProvider));

        clock = provider;
        FrameBudget = frameBudget;
        Capacity = capacity;
        this.retryInterval = retryInterval;
        this.maximumLifetime = maximumLifetime;
        this.maximumAttempts = maximumAttempts;
        cumulative = lastAcknowledgedSequence;
        newestSent = lastAcknowledgedSequence;
        lastReading = provider.GetTimestamp();
    }

    /// <summary>
    /// Queues the letters together or not at all. False is back-pressure (the batch is longer than the window, or
    /// the window has no room for it); the caller keeps the letters.
    /// </summary>
    public bool TryEnqueueBatch(IReadOnlyList<ReadOnlyMemory<byte>> letterPayloads,
        out IReadOnlyList<EdServerReliableTransmission> transmissions)
    {
        ArgumentNullException.ThrowIfNull(letterPayloads);
        lock (gate)
        {
            RefuseWhenClosed();
            transmissions = [];
            var count = letterPayloads.Count;
            if (count > Capacity) return false;

            var letters = new ReadOnlyMemory<byte>[count];
            var largest = FrameBudget.MaximumLetterPayloadBytes;
            for (var i = 0; i < count; i++)
            {
                letters[i] = letterPayloads[i];
                if (letters[i].Length < 1 || letters[i].Length > largest)
                    throw new InvalidDataException("An encoded reliable letter exceeds the explicit MTU budget or is empty.");
            }

            var now = ReadClock();
            if (_pending.Count + count > Capacity || SentSpan() + count > Capacity) return false;
            if (count == 0) return true;

            // Everything that can fail is done before the queue and the sequence are touched.
            var queued = new Waiting[count];
            var handedOut = new EdServerReliableTransmission[count];
            try
            {
                var sequence = newestSent;
                for (var i = 0; i < count; i++)
                {
                    sequence = EdServerHandshakeMachine.Next(sequence);
                    queued[i] = new Waiting(sequence, letters[i].ToArray(), now);
                    handedOut[i] = new EdServerReliableTransmission(sequence, 1, queued[i].Payload);
                }
                _pending.EnsureCapacity(_pending.Count + count);
            }
            catch
            {
                foreach (var entry in queued) entry?.Wipe();
                foreach (var snapshot in handedOut) snapshot?.Dispose();
                throw;
            }

            foreach (var entry in queued) _pending.Add(entry.Sequence, entry);
            newestSent = queued[^1].Sequence;
            transmissions = Array.AsReadOnly(handedOut);
            return true;
        }
    }

    /// <summary>
    /// Takes the peer's ACK: everything up to its sequence and every letter a mask bit names is done. False (and no
    /// change at all) when the ACK speaks of something that was never sent or lies behind the cumulative position.
    /// </summary>
    public bool TryAcknowledge(EdServerAckMessage acknowledgement)
    {
        if (acknowledgement.Sequence == 0 || acknowledgement.SelectiveMask > HighestMask
            || acknowledgement.Allowance > HighestAllowance)
            throw new ArgumentOutOfRangeException(nameof(acknowledgement));
        lock (gate)
        {
            RefuseWhenClosed();
            var span = SentSpan();
            var covered = Steps(cumulative, acknowledgement.Sequence);
            if (covered > span) return false;
            int mask = acknowledgement.SelectiveMask;
            for (var bit = 0; bit < MaskBits; bit++)
            {
                if ((mask >> bit & 1) != 0 && covered + bit + FirstMaskStep > span) return false;
            }

            ReadClock();

            foreach (var entry in InWindowOrder())
            {
                var position = Steps(cumulative, entry.Sequence);
                var named = position - covered - FirstMaskStep;
                var done = position <= covered || (named >= 0 && named < MaskBits && (mask >> named & 1) != 0);
                if (!done) continue;
                _pending.Remove(entry.Sequence);
                entry.Wipe();
            }
            cumulative = acknowledgement.Sequence;
            return true;
        }
    }

    /// <summary>
    /// The letters whose retry interval has passed since their last send, in window order, each as a new snapshot.
    /// Closes the stream when one of them has already been sent as often as allowed.
    /// </summary>
    public IReadOnlyList<EdServerReliableTransmission> ClaimDueRetransmissions()
    {
        lock (gate)
        {
            RefuseWhenClosed();
            var now = ReadClock();

            List<Waiting>? due = null;
            foreach (var entry in InWindowOrder())
            {
                if (clock.GetElapsedTime(entry.LastSend, now) < retryInterval) continue;
                if (entry.Sends >= maximumAttempts) CloseAndRefuse(EdServerReliableOutboxState.RetryLimitExceeded);
                (due ??= []).Add(entry);
            }
            if (due is null) return [];

            var handedOut = new EdServerReliableTransmission[due.Count];
            try
            {
                for (var i = 0; i < handedOut.Length; i++)
                    handedOut[i] = new EdServerReliableTransmission(due[i].Sequence, due[i].Sends + 1, due[i].Payload);
            }
            catch
            {
                foreach (var snapshot in handedOut) snapshot?.Dispose();
                throw;
            }
            foreach (var entry in due)
            {
                entry.Sends++;
                entry.LastSend = now;
            }
            return Array.AsReadOnly(handedOut);
        }
    }

    public IReadOnlyList<ushort> PendingSequences()
    {
        lock (gate)
        {
            var ordered = InWindowOrder();
            var sequences = new ushort[ordered.Count];
            for (var i = 0; i < sequences.Length; i++) sequences[i] = ordered[i].Sequence;
            return Array.AsReadOnly(sequences);
        }
    }

    /// <summary>Throws when the stream is closed or closes at this reading of the clock.</summary>
    public void VerifyActive()
    {
        lock (gate)
        {
            RefuseWhenClosed();
            ReadClock();
        }
    }

    public void Revoke()
    {
        lock (gate)
        {
            if (state == EdServerReliableOutboxState.Active) Close(EdServerReliableOutboxState.Revoked);
        }
    }

    public void Dispose() => Revoke();

    // The one clock reading of a call: step back first, then the age of every waiting letter.
    private long ReadClock()
    {
        var now = clock.GetTimestamp();
        if (clock.GetElapsedTime(lastReading, now) < TimeSpan.Zero)
            CloseAndRefuse(EdServerReliableOutboxState.ClockRollback);
        foreach (var entry in _pending.Values)
        {
            if (clock.GetElapsedTime(entry.FirstSend, now) >= maximumLifetime)
                CloseAndRefuse(EdServerReliableOutboxState.Expired);
        }
        lastReading = now;
        return now;
    }

    private void RefuseWhenClosed()
    {
        if (state != EdServerReliableOutboxState.Active) throw Closed();
    }

    private void CloseAndRefuse(EdServerReliableOutboxState reason)
    {
        Close(reason);
        throw Closed();
    }

    private InvalidOperationException Closed() => new($"The reliable outbox is closed ({state}).");

    private void Close(EdServerReliableOutboxState reason)
    {
        state = reason;
        foreach (var entry in _pending.Values) entry.Wipe();
        _pending.Clear();
    }

    // The waiting letters by rising distance from the cumulative position. All of them lie in the sent span.
    private List<Waiting> InWindowOrder()
    {
        var ordered = new List<Waiting>(_pending.Count);
        var sequence = cumulative;
        for (var left = SentSpan(); left > 0 && ordered.Count < _pending.Count; left--)
        {
            sequence = EdServerHandshakeMachine.Next(sequence);
            if (_pending.TryGetValue(sequence, out var entry)) ordered.Add(entry);
        }
        return ordered;
    }

    private int SentSpan() => Steps(cumulative, newestSent);

    // How many times "next" leads from one sequence to the other: 0 when equal, otherwise 1 to 65 534.
    private static int Steps(ushort from, ushort to)
    {
        var steps = to - from;
        return steps < 0 ? steps + SequenceCount : steps;
    }

    private sealed class Waiting(ushort sequence, byte[] letter, long sentAt)
    {
        internal ushort Sequence { get; } = sequence;
        // The outbox's own copy of the letter; zeroed when the letter leaves the queue.
        public byte[] Payload { get; } = letter;
        internal long FirstSend { get; } = sentAt;
        internal long LastSend { get; set; } = sentAt;
        internal int Sends { get; set; } = 1;

        internal void Wipe() => CryptographicOperations.ZeroMemory(Payload);
    }
}
