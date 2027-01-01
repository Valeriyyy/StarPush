namespace Database.Writeback;

/// <summary>
/// The log sequence number of a commit in a SQL Server database: ten bytes, kept as upper-case hex, so that text order
/// is log order.
/// </summary>
/// <remarks>
/// SQL Server Writeback keeps its Writeback Position as one of these (ADR 0009). Every change a transaction made is
/// captured under its commit's number.
/// </remarks>
public readonly record struct CommitLsn : IComparable<CommitLsn> {
    private const int Bytes = 10;
    private readonly string? _hex;

    private CommitLsn(string hex) => _hex = hex;

    /// <summary>Before every commit.</summary>
    public static CommitLsn Zero { get; } = new(new string('0', Bytes * 2));

    public static CommitLsn From(byte[] lsn) => lsn.Length == Bytes
        ? new CommitLsn(Convert.ToHexString(lsn))
        : throw new FormatException($"A commit LSN has {Bytes} bytes, not {lsn.Length}.");

    public static CommitLsn From(WritebackPosition position) {
        try {
            return From(Convert.FromHexString(position.Value));
        } catch (FormatException ex) {
            throw new FormatException($"'{position.Value}' is not a SQL Server commit LSN.", ex);
        }
    }

    public byte[] ToBytes() => Convert.FromHexString(ToString());

    public WritebackPosition ToWritebackPosition() => new(ToString());

    public static CommitLsn Later(CommitLsn left, CommitLsn right) => left > right ? left : right;

    public int CompareTo(CommitLsn other) => string.CompareOrdinal(ToString(), other.ToString());

    public static bool operator <(CommitLsn left, CommitLsn right) => left.CompareTo(right) < 0;
    public static bool operator >(CommitLsn left, CommitLsn right) => left.CompareTo(right) > 0;
    public static bool operator <=(CommitLsn left, CommitLsn right) => left.CompareTo(right) <= 0;
    public static bool operator >=(CommitLsn left, CommitLsn right) => left.CompareTo(right) >= 0;

    public override string ToString() => _hex ?? Zero._hex!;
}
