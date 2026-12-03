using MySqlCdc.Constants;

namespace Database.Writeback;

internal sealed record MySqlBinlogColumn(string Name, ColumnType Type, bool Unsigned, int? Collation,
    IReadOnlyList<string>? Members, bool IsSet);
