using System.Globalization;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Client.Storage;

// Three numbers of a location. No unit and no meaning is claimed for them here.
public readonly record struct NativeLocationVector3(
    [property: JsonRequired] double X, [property: JsonRequired] double Y, [property: JsonRequired] double Z);

// The typed form of the game's location text. Every member must be present in a stored document.
public readonly record struct NativeLocationStringValue([property: JsonRequired] ulong Address,
    [property: JsonRequired] NativeLocationVector3 Position, [property: JsonRequired] NativeLocationVector3 RotationVector, [property: JsonRequired] bool FrameFlag);

// Strict converter between location text and NativeLocationStringValue. Two layouts exist: eight fields
// (address first) and thirteen fields (the address split into six small integers). Only complete, bounded,
// culture-independent numbers are accepted; nothing is guessed, wrapped or normalised.
public static class NativeLocationStringCodec {
    public const int MaximumTextLength = 512, MaximumTokenLength = 64;

    private const int PlainFieldCount = 8;
    private const int PackedFieldCount = 13;
    private const string Separator = ",";
    private const string PackedSeparator = ", ";

    // Address layout, low bit first: mass code (3 bits), sector Z, sector Y, sector X, system index, body index (9 bits).
    private const int MassCodeBits = 3;
    private const int WidestSectorXz = 14;
    private const int WidestSectorY = 13;
    private const int NarrowestSystemIndex = 11;
    private const int BodyShift = 55;
    private const uint LargestMassCode = 7;
    private const uint LargestBody = 511;

    public static NativeLocationStringValue Parse(string value) {
        ArgumentNullException.ThrowIfNull(value, nameof(value));
        return TryParse(value, out var location) ? location : throw new FormatException("Expected eight or thirteen bounded native location fields.");
    }

    public static bool TryParse(string? value, out NativeLocationStringValue location) {
        var accepted = Read(value, out var result);
        location = accepted ? result : default;
        return accepted;
    }

    private static bool Read(string? text, out NativeLocationStringValue result) {
        result = default;
        if (text is not { Length: <= MaximumTextLength }) return false;
        var pieces = text.Split(',');
        ulong address;
        int next;
        if (pieces.Length == PlainFieldCount) {
            if (!Bounded(pieces) || !Whole(pieces[0], out address)) return false;
            next = 1;
        } else if (pieces.Length == PackedFieldCount) {
            for (var index = 0; index < pieces.Length; index++) pieces[index] = pieces[index].Trim(' ');
            if (!Bounded(pieces) || PackedAddress(pieces) is not { } packed) return false;
            address = packed;
            next = 6;
        } else return false;
        Span<double> numbers = stackalloc double[6];
        for (var index = 0; index < numbers.Length; index++) {
            if (Real(pieces[next + index]) is not { } number) return false;
            numbers[index] = number;
        }
        var complete = Whole32(pieces[next + 6], out var flag);
        if (complete) result = new(address, new(numbers[0], numbers[1], numbers[2]), new(numbers[3], numbers[4], numbers[5]), flag != 0);
        return complete;
    }

    public static string FormatPacked(NativeLocationStringValue value) {
        RequireFinite(value);
        var address = value.Address;
        var mass = (int)(address & LargestMassCode);
        var sectorZShift = MassCodeBits;
        var sectorYShift = sectorZShift + WidestSectorXz - mass;
        var sectorXShift = sectorYShift + WidestSectorY - mass;
        var systemShift = sectorXShift + WidestSectorXz - mass;
        var sectorZ = Field(address, sectorZShift, WidestSectorXz - mass) << mass;
        var sectorY = Field(address, sectorYShift, WidestSectorY - mass) << mass;
        var sectorX = Field(address, sectorXShift, WidestSectorXz - mass) << mass;
        var system = Field(address, systemShift, BodyShift - systemShift);
        var body = address >> BodyShift;
        return string.Join(PackedSeparator,
            Digits(sectorX), Digits(sectorY), Digits(sectorZ), Digits((ulong)mass), Digits(system), Digits(body),
            Shortest(value.Position.X), Shortest(value.Position.Y), Shortest(value.Position.Z),
            Shortest(value.RotationVector.X), Shortest(value.RotationVector.Y), Shortest(value.RotationVector.Z),
            Flag(value.FrameFlag));
    }

    public static string Format(NativeLocationStringValue value) {
        RequireFinite(value);
        return string.Join(Separator,
            Digits(value.Address),
            Shortest(value.Position.X), Shortest(value.Position.Y), Shortest(value.Position.Z),
            Shortest(value.RotationVector.X), Shortest(value.RotationVector.Y), Shortest(value.RotationVector.Z),
            Flag(value.FrameFlag));
    }

    // The six leading integers of the packed layout as one address, or null when any is malformed or out of range.
    private static ulong? PackedAddress(string[] pieces) {
        // Non-short-circuit on purpose: every token is read so all six values exist below.
        var readable = Whole32(pieces[0], out var sectorX) & Whole32(pieces[1], out var sectorY) & Whole32(pieces[2], out var sectorZ)
                       & Whole32(pieces[3], out var massCode) & Whole32(pieces[4], out var system) & Whole32(pieces[5], out var body);
        if (!readable || massCode > LargestMassCode || body > LargestBody) return null;
        var mass = (int)massCode;
        var grid = (1u << mass) - 1;
        if (sectorX >= 1u << WidestSectorXz || sectorY >= 1u << WidestSectorY || sectorZ >= 1u << WidestSectorXz) return null;
        if (((sectorX | sectorY | sectorZ) & grid) != 0) return null;
        var systemBits = NarrowestSystemIndex + 3 * mass;
        if (system > (1UL << systemBits) - 1) return null;
        var sectorYShift = MassCodeBits + WidestSectorXz - mass;
        var sectorXShift = sectorYShift + WidestSectorY - mass;
        var systemShift = sectorXShift + WidestSectorXz - mass;
        return massCode
               | (ulong)(sectorZ >> mass) << MassCodeBits
               | (ulong)(sectorY >> mass) << sectorYShift
               | (ulong)(sectorX >> mass) << sectorXShift
               | (ulong)system << systemShift
               | (ulong)body << BodyShift;
    }

    private static ulong Field(ulong address, int shift, int width) => address >> shift & ((1UL << width) - 1);

    private static bool Bounded(string[] pieces)
        => Array.TrueForAll(pieces, piece => piece.Length is > 0 and <= MaximumTokenLength);

    private static bool OnlyAsciiDigits(ReadOnlySpan<char> text) {
        foreach (var symbol in text)
            if (!char.IsAsciiDigit(symbol)) return false;
        return text.Length > 0;
    }

    private static bool Whole(string token, out ulong number) {
        number = 0;
        return OnlyAsciiDigits(token) && ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool Whole32(string token, out uint number) {
        number = 0;
        return OnlyAsciiDigits(token) && uint.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    // [sign] digits [. digits] [e|E [sign] digits], with at least one digit in the mantissa. Names such as NaN never match.
    private static double? Real(string token) {
        var text = token.AsSpan();
        var at = 0;
        if (at < text.Length && text[at] is '+' or '-') at++;
        var mantissaDigits = SkipDigits(text, ref at);
        if (at < text.Length && text[at] == '.') {
            at++;
            mantissaDigits += SkipDigits(text, ref at);
        }
        if (mantissaDigits == 0) return null;
        if (at < text.Length && text[at] is 'e' or 'E') {
            at++;
            if (at < text.Length && text[at] is '+' or '-') at++;
            if (SkipDigits(text, ref at) == 0) return null;
        }
        if (at != text.Length) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
    }

    private static int SkipDigits(ReadOnlySpan<char> text, ref int at) {
        var start = at;
        while (at < text.Length && char.IsAsciiDigit(text[at])) at++;
        return at - start;
    }

    private static void RequireFinite(NativeLocationStringValue value) {
        if (AllFinite(value.Position) && AllFinite(value.RotationVector)) return;
        throw new ArgumentOutOfRangeException(nameof(value), "Native location components must be finite doubles.");
    }

    private static bool AllFinite(NativeLocationVector3 vector) => double.IsFinite(vector.X) && double.IsFinite(vector.Y) && double.IsFinite(vector.Z);

    private static string Digits(ulong number) => number.ToString(CultureInfo.InvariantCulture);
    private static string Shortest(double number) => number.ToString("R", CultureInfo.InvariantCulture);
    private static string Flag(bool set) => set ? "1" : "0";
}
