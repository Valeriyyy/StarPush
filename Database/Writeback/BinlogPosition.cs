using System.Globalization;

namespace Database.Writeback;

/// <summary>
/// A place in a MySQL server's binary log: a file and a byte offset in it. Positions compare in log order, since
/// the server numbers its files in sequence (<c>binlog.000041</c> comes before <c>binlog.000042</c>).
/// </summary>
/// <remarks>
/// MySQL Writeback keeps its Writeback Position as one of these rather than as a GTID set: the binlog reader it uses
/// cannot encode a GTID set that contains a tagged GTID, and every one of this application's own writes adds one
/// (ADR 0008).
/// </remarks>
public readonly record struct BinlogPosition(string File, long Offset) : IComparable<BinlogPosition> {
    public static BinlogPosition Parse(string text) {
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !long.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) {
            throw new FormatException($"'{text}' is not a binary log position (file:offset).");
        }
        return new BinlogPosition(text[..colon], offset);
    }

    public static BinlogPosition From(WritebackPosition position) => Parse(position.Value);

    public WritebackPosition ToWritebackPosition() => new(ToString());

    /// <summary>The sequence number the server gives the file, from its numeric extension.</summary>
    public long Sequence {
        get {
            var dot = File.LastIndexOf('.');
            return dot >= 0 && long.TryParse(File.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        }
    }

    public int CompareTo(BinlogPosition other) {
        var byFile = Sequence.CompareTo(other.Sequence);
        return byFile != 0 ? byFile : Offset.CompareTo(other.Offset);
    }

    public static bool operator <(BinlogPosition left, BinlogPosition right) => left.CompareTo(right) < 0;
    public static bool operator >(BinlogPosition left, BinlogPosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(BinlogPosition left, BinlogPosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(BinlogPosition left, BinlogPosition right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{File}:{Offset.ToString(CultureInfo.InvariantCulture)}";
}
