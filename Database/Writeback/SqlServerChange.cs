namespace Database.Writeback;

/// <summary>A row change with its place inside its transaction: which statement, then which row of it.</summary>
internal sealed record SqlServerChange(int Command, byte[] Sequence, RowChange Change) : IComparable<SqlServerChange> {
    public int CompareTo(SqlServerChange? other) {
        if (other is null) {
            return 1;
        }
        var byCommand = Command.CompareTo(other.Command);
        return byCommand != 0 ? byCommand : Sequence.AsSpan().SequenceCompareTo(other.Sequence);
    }
}
