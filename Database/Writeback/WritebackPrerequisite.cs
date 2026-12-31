namespace Database.Writeback;

/// <summary>Something the user must change before Writeback can run, or know about it, and the SQL that does it.</summary>
public sealed record WritebackPrerequisite(string Message, string? FixSql = null,
    WritebackPrerequisiteKind Kind = WritebackPrerequisiteKind.Required);
