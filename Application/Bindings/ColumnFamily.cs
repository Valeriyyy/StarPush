namespace Application.Bindings;

/// <summary>The shape of a target column, once the dialect's type name has been classified.</summary>
internal enum ColumnFamily {
    Unknown,
    Text,
    Integer,
    Decimal,
    Boolean,
    Date,
    Time,
    Timestamp
}
