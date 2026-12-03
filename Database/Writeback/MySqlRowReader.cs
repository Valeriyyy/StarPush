using MySqlCdc.Constants;
using MySqlCdc.Events;
using MySqlCdc.Parsers;
using MySqlCdc.Providers.MySql;
using System.Globalization;
using System.Text;

namespace Database.Writeback;

/// <summary>
/// Turns a binary log row into column name to value, with each value as MySqlConnector would read it from the
/// table: the binlog reader hands unsigned integers over signed, DECIMAL as text, TEXT and JSON as bytes, and
/// ENUM and SET as numbers.
/// </summary>
/// <remarks>
/// Built once per table map, since a table's shape can change between transactions. Needs
/// <c>binlog_row_metadata = FULL</c> for column names; without it the table cannot be read at all.
/// </remarks>
internal sealed class MySqlRowReader {
    private const int BinaryCollation = 63;

    private readonly Column[] _columns;

    private sealed record Column(string Name, ColumnType Type, bool Unsigned, int? Collation,
        IReadOnlyList<string>? Members, bool IsSet);

    public MySqlRowReader(TableMapEvent map) {
        var metadata = map.TableMetadata;
        if (metadata?.ColumnNames is not { } names || names.Count != map.ColumnTypes.Length) {
            throw new InvalidOperationException(
                $"The binary log does not name the columns of {map.DatabaseName}.{map.TableName}. Writeback needs binlog_row_metadata = FULL.");
        }

        _columns = new Column[names.Count];
        int numeric = 0, character = 0, enums = 0, sets = 0;
        for (var i = 0; i < names.Count; i++) {
            int type = map.ColumnTypes[i], meta = map.ColumnMetadata[i];
            if (type == (int)ColumnType.String) {
                RowEventParser.GetActualStringType(ref type, ref meta);
            }
            var columnType = (ColumnType)type;

            var unsigned = false;
            if (IsNumeric(columnType)) {
                unsigned = metadata.Signedness is { } signedness && numeric < signedness.Length && signedness[numeric];
                numeric++;
            }

            int? collation = null;
            if (IsCharacter(columnType)) {
                collation = metadata.ColumnCharsets is { } charsets && character < charsets.Count
                    ? charsets[character]
                    : metadata.DefaultCharset is { } defaults
                        ? defaults.CharsetCollations.TryGetValue(character, out var own) ? own : defaults.DefaultCharsetCollation
                        : null;
                character++;
            }

            IReadOnlyList<string>? members = null;
            if (columnType is ColumnType.Enum) {
                members = metadata.EnumStringValues is { } values && enums < values.Count ? values[enums] : null;
                enums++;
            } else if (columnType is ColumnType.Set) {
                members = metadata.SetStringValues is { } values && sets < values.Count ? values[sets] : null;
                sets++;
            }

            _columns[i] = new Column(names[i], columnType, unsigned, collation, members, columnType is ColumnType.Set);
        }
    }

    public Dictionary<string, object?> Read(RowData row) {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < _columns.Length; i++) {
            values[_columns[i].Name] = Normalize(_columns[i], row.Cells[i]);
        }
        return values;
    }

    private static object? Normalize(Column column, object? value) => value switch {
        null => null,
        byte b when !column.Unsigned => (sbyte)b,
        short s when column.Unsigned => (ushort)s,
        int n when column.Unsigned && column.Type is ColumnType.Int24 => n & 0xFFFFFF,
        int n when column.Unsigned && column.Type is ColumnType.Long => (uint)n,
        long n when column.Unsigned && column.Type is ColumnType.LongLong => (ulong)n,
        string text when column.Type is ColumnType.NewDecimal =>
            decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture),
        byte[] json when column.Type is ColumnType.Json => JsonParser.Parse(json),
        byte[] bytes when column.Collation is { } collation and not BinaryCollation => Decode(bytes, collation),
        int index when column.Type is ColumnType.Enum =>
            index == 0 || column.Members is null || index > column.Members.Count ? "" : column.Members[index - 1],
        long bits when column.IsSet && column.Members is { } members =>
            string.Join(",", members.Where((_, i) => (bits & (1L << i)) != 0)),
        bool[] bit => bit.Length == 1 ? bit[0] : bit.Select((set, i) => set ? 1UL << i : 0).Aggregate(0UL, (a, v) => a | v),
        _ => value
    };

    /// <summary>The Latin-1 collations decode as Latin-1; everything else this reads is UTF-8 (ADR 0008).</summary>
    private static string Decode(byte[] bytes, int collation) =>
        collation is 5 or 8 or 15 or 31 or 47 or 48 or 49 or 94
            ? Encoding.Latin1.GetString(bytes)
            : Encoding.UTF8.GetString(bytes);

    private static bool IsNumeric(ColumnType type) => type is ColumnType.Tiny or ColumnType.Short or ColumnType.Int24
        or ColumnType.Long or ColumnType.LongLong or ColumnType.Float or ColumnType.Double or ColumnType.NewDecimal;

    private static bool IsCharacter(ColumnType type) => type is ColumnType.String or ColumnType.VarChar
        or ColumnType.VarString or ColumnType.Blob or ColumnType.TinyBlob or ColumnType.MediumBlob or ColumnType.LongBlob;
}
