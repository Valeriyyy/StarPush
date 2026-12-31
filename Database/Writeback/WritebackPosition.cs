namespace Database.Writeback;

/// <summary>
/// An opaque position in a database's change stream, serialised by its engine (Postgres: an LSN; MySQL: a binary
/// log file and offset; SQL Server: a commit LSN). Only the engine that produced it can interpret it.
/// </summary>
public readonly record struct WritebackPosition(string Value) {
    public override string ToString() => Value;
}
