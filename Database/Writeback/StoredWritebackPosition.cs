namespace Database.Writeback;

public sealed record StoredWritebackPosition(WritebackPosition Position, DateTime At);
