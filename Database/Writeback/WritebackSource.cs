namespace Database.Writeback;

/// <summary>
/// A Two-way Target Table and the columns of it Writeback reads: the Key Mapping, the Writeback Key and every field
/// written back.
/// </summary>
/// <remarks>
/// Postgres and MySQL stream whole rows and need only the table. SQL Server captures a fixed set of columns, chosen
/// when the Capture is made (ADR 0009).
/// </remarks>
public sealed record WritebackSource(WritebackTable Table, IReadOnlyList<string> Columns);
