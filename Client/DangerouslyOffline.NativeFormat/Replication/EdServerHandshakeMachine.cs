namespace DangerouslyOffline.NativeFormat.Replication;

public enum EdServerHandshakeState { Disconnected, AwaitingAcknowledgement, Established }

/// <summary>
/// The server's half of the SYNC / ACK exchange of one client connection. It is handed parsed letters, says which
/// SYNC to answer with and remembers the two sequences and how the client frames its letters. No bytes, no clock,
/// no lock: the owner serialises access. Contract: docs/contracts/protocol/EdServerHandshakeMachine.md.
/// </summary>
public sealed class EdServerHandshakeMachine
{
    private const ushort HighestSequence = ushort.MaxValue;
    private const int NarrowestServerTypeBits = 3, NarrowestPeerTypeBits = 1, WidestTypeBits = 16;
    private const int HighestMask = 1023, HighestAllowance = 63;

    private const string OutsideExchange = "The soft SYNC acknowledgement is outside the outstanding exchange.";

    // What this server advertises; the answer to a SYNC is this record with the two sequences filled in.
    private readonly EdServerSyncMessage advertised;

    public EdServerHandshakeState State { get; private set; }

    public ushort RemoteSequence { get; private set; }

    public ushort LocalSequence { get; private set; }

    public int IncomingLetterTypeBits { get; private set; } = EdServerControlMessageCodec.InitialLetterTypeBits;

    public bool IncomingLengthDelimited { get; private set; }

    public byte IncomingAlignmentMode { get; private set; }

    public EdServerSyncMessage? PendingSync { get; private set; }

    /// <summary>
    /// The game resets a connection that receives a different hard SYNC (handler at 0x4C3F280, reset at 0x4C26CA0).
    /// Here that is a second machine with a new seed which has already taken the SYNC; this one stays as it is and
    /// the owner decides which of the two lives on.
    /// </summary>
    public EdServerHandshakeMachine CreateRestart(EdServerSyncMessage incoming, ushort newSequenceSeed)
    {
        // Without an exchange the SYNC is not looked at, so it may even be missing.
        if (State == EdServerHandshakeState.Disconnected || incoming.Acknowledgement != 0
            || incoming.Sequence == RemoteSequence)
            throw new InvalidOperationException("A restart requires a different hard SYNC on an existing exchange.");
        var fresh = new EdServerHandshakeMachine(advertised, newSequenceSeed);
        fresh.ReceiveSync(incoming);
        return fresh;
    }

    /// <param name="serverParameters">The SYNC this server advertises: a server's, without a key.</param>
    /// <param name="lastAcknowledgedLocalSequence">The seed; the first answer carries the sequence after it.</param>
    public EdServerHandshakeMachine(EdServerSyncMessage serverParameters, ushort lastAcknowledgedLocalSequence)
    {
        ArgumentNullException.ThrowIfNull(serverParameters);
        if (lastAcknowledgedLocalSequence == 0)
            throw new ArgumentOutOfRangeException(nameof(lastAcknowledgedLocalSequence));
        if (serverParameters.IsClient
            || serverParameters.LetterTypeBits < NarrowestServerTypeBits
            || serverParameters.LetterTypeBits > WidestTypeBits
            || !serverParameters.EncryptedKeyBytes.IsEmpty)
            throw new ArgumentException("This handshake machine supports server mode3 without mode2 key exchange.",
                nameof(serverParameters));
        advertised = serverParameters;
        LocalSequence = lastAcknowledgedLocalSequence;
    }

    /// <summary>
    /// Takes a SYNC of the client. A hard one (acknowledgement 0) is answered: the answer is returned and kept as
    /// <see cref="PendingSync"/>. A soft one that names our sequence completes the exchange and needs no answer.
    /// </summary>
    public EdServerSyncMessage? ReceiveSync(EdServerSyncMessage incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        // The SYNC is judged by itself first; where the exchange stands comes after.
        if (incoming.Protocol != advertised.Protocol || incoming.BuildRevision != advertised.BuildRevision
            || incoming.BaseRevision != advertised.BaseRevision || !incoming.IsClient)
            throw new InvalidDataException("The SYNC protocol, peer role or build revisions do not match this local session.");
        if (incoming.Sequence == 0)
            throw new InvalidDataException("The client advertised a disconnected/error SYNC.");
        if (incoming.LetterTypeBits < NarrowestPeerTypeBits || incoming.LetterTypeBits > WidestTypeBits)
            throw new InvalidDataException("The peer's letter type width is outside the verified range.");
        if (!incoming.EncryptedKeyBytes.IsEmpty)
            throw new NotSupportedException("Mode2 key exchange is not implemented.");

        var hard = incoming.Acknowledgement == 0;
        switch (State)
        {
            case EdServerHandshakeState.Disconnected:
                if (!hard) throw new InvalidDataException(OutsideExchange);
                LocalSequence = Next(LocalSequence);
                State = EdServerHandshakeState.AwaitingAcknowledgement;
                RemoteSequence = incoming.Sequence;
                break;

            case EdServerHandshakeState.AwaitingAcknowledgement:
                if (!hard)
                {
                    if (incoming.Acknowledgement != LocalSequence) throw new InvalidDataException(OutsideExchange);
                    State = EdServerHandshakeState.Established;
                    RemoteSequence = incoming.Sequence;
                    TakeFraming(incoming);
                    PendingSync = null;
                    return null;
                }
                // Another hard SYNC before the acknowledgement: same local sequence, the newest peer sequence.
                RemoteSequence = incoming.Sequence;
                break;

            default:
                if (!hard) throw new InvalidDataException(OutsideExchange);
                if (incoming.Sequence != RemoteSequence)
                    throw new NotSupportedException("A new hard SYNC after establishment requires the reconnect state machine.");
                // A replay of the SYNC that opened this exchange is answered again; the exchange stays established.
                break;
        }

        TakeFraming(incoming);
        var answer = advertised with { Sequence = LocalSequence, Acknowledgement = RemoteSequence };
        PendingSync = answer;
        return answer;
    }

    /// <summary>True when this ACK names our sequence while we wait for exactly that; anything else changes nothing.</summary>
    public bool ReceiveAcknowledgement(EdServerAckMessage acknowledgement)
    {
        if (acknowledgement.Sequence == 0 || acknowledgement.SelectiveMask > HighestMask
            || acknowledgement.Allowance > HighestAllowance)
            throw new ArgumentOutOfRangeException(nameof(acknowledgement));
        // Invariant: in AwaitingAcknowledgement, LocalSequence is exactly the one after the seed, because no transition
        // ever returns to this state. If one ever does (R3/R4 work), compare with the sequence after the last
        // acknowledged one instead.
        if (State != EdServerHandshakeState.AwaitingAcknowledgement || acknowledgement.Sequence != LocalSequence)
            return false;
        State = EdServerHandshakeState.Established;
        PendingSync = null;
        return true;
    }

    public static ushort Next(ushort sequence)
    {
        if (sequence == 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        return sequence == HighestSequence ? (ushort)1 : (ushort)(sequence + 1);
    }

    private void TakeFraming(EdServerSyncMessage from)
    {
        IncomingLetterTypeBits = from.LetterTypeBits;
        IncomingLengthDelimited = from.LengthDelimited;
        IncomingAlignmentMode = from.AlignmentMode;
    }
}
