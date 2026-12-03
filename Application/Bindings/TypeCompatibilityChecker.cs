using Database.Models;
using Salesforce.Avro;
using Salesforce.Writeback;

namespace Application.Bindings;

/// <summary>
/// Decides whether a Salesforce Field Type can be written into a Target Column.
/// </summary>
/// <remarks>
/// A pure function of Field Type, column metadata and dialect, so it is exhaustively testable without a
/// database. Errors are deliberately narrow — reserved for mappings that cannot succeed at all — because this
/// matrix has to be right about four SQL dialects, and every gap in it would otherwise become a mapping the
/// user is forbidden to create even though it would have worked.
/// </remarks>
public static class TypeCompatibilityChecker {

    /// <summary>A Salesforce record ID is always 18 characters in its case-safe form.</summary>
    private const int SalesforceIdLength = 18;

    /// <summary>
    /// The standard Salesforce maximum length per Field Type, used to warn about truncation.
    /// </summary>
    /// <remarks>
    /// These are Salesforce's defaults, not the org's actual per-field lengths — a custom text field may be
    /// shorter. Reading real lengths needs the REST describe, which the spec leaves for later; until then a
    /// warning here is conservative in the right direction.
    /// </remarks>
    private static readonly Dictionary<SalesforceFieldType, int> StandardMaxLengths = new() {
        [SalesforceFieldType.Text] = 255,
        [SalesforceFieldType.Email] = 80,
        [SalesforceFieldType.Url] = 255,
        [SalesforceFieldType.Phone] = 40,
        [SalesforceFieldType.EntityId] = SalesforceIdLength,
        [SalesforceFieldType.ExternalId] = 255,
        [SalesforceFieldType.DynamicEnum] = 255,
        [SalesforceFieldType.StaticEnum] = 255,
        [SalesforceFieldType.MultiEnum] = 4099,
        [SalesforceFieldType.StringPlusClob] = 131072
    };

    /// <summary>The shape of a target column, once the dialect's type name has been classified.</summary>
    private enum ColumnFamily {
        Unknown,
        Text,
        Integer,
        Decimal,
        Boolean,
        Date,
        Time,
        Timestamp
    }

    public static FieldCompatibility Check(string salesforceFieldName, SalesforceFieldType fieldType,
        ColumnMetadata column, TargetDatabaseEngine engine) {
        ArgumentNullException.ThrowIfNull(column);

        var family = Classify(column.DataType, engine);
        var (level, message) = Evaluate(fieldType, family, column, engine);

        return new FieldCompatibility {
            SalesforceFieldName = salesforceFieldName,
            TargetColumnName = column.ColumnName,
            FieldType = fieldType,
            Level = level,
            Message = message
        };
    }

    /// <summary>
    /// Checks the column nominated as the Key Mapping. Stricter than an ordinary text mapping: a truncated
    /// record ID does not lose a detail, it makes every UPDATE and DELETE match the wrong row or none.
    /// </summary>
    public static FieldCompatibility CheckKeyColumn(ColumnMetadata column, TargetDatabaseEngine engine) {
        ArgumentNullException.ThrowIfNull(column);

        var family = Classify(column.DataType, engine);

        var (level, message) = family switch {
            ColumnFamily.Text when column.MaxLength is int len && len < SalesforceIdLength =>
                (CompatibilityLevel.Error,
                    $"Key Mapping column '{column.ColumnName}' holds {len} characters but a Salesforce record ID is {SalesforceIdLength}. A truncated ID would match the wrong rows."),
            // An Error, never a Warning (ADR 0005): an event can arrive more than once, and only a unique key
            // lets a repeated CREATE land on the row it already wrote.
            ColumnFamily.Text when !column.IsUnique =>
                (CompatibilityLevel.Error,
                    $"Key Mapping column '{column.ColumnName}' needs a unique constraint or primary key. Change events can be delivered more than once, and without one a repeated CREATE cannot find the row it already wrote."),
            ColumnFamily.Text =>
                (CompatibilityLevel.Compatible, $"Key Mapping column '{column.ColumnName}' can hold a Salesforce record ID."),
            _ =>
                (CompatibilityLevel.Error,
                    $"Key Mapping column '{column.ColumnName}' is '{column.DataType}'. A Salesforce record ID is an {SalesforceIdLength}-character string and needs a text column.")
        };

        return new FieldCompatibility {
            SalesforceFieldName = "MappedSFKey",
            TargetColumnName = column.ColumnName,
            FieldType = SalesforceFieldType.EntityId,
            Level = level,
            Message = message
        };
    }

    /// <summary>
    /// Checks the column nominated to carry the soft delete flag.
    /// </summary>
    public static FieldCompatibility CheckSoftDeleteColumn(ColumnMetadata column, TargetDatabaseEngine engine) {
        ArgumentNullException.ThrowIfNull(column);

        var family = Classify(column.DataType, engine);

        var (level, message) = family switch {
            ColumnFamily.Boolean =>
                (CompatibilityLevel.Compatible, $"Soft delete column '{column.ColumnName}' is boolean."),
            ColumnFamily.Integer =>
                (CompatibilityLevel.Warning,
                    $"Soft delete column '{column.ColumnName}' is '{column.DataType}'; the flag will be stored as 0 and 1."),
            _ =>
                (CompatibilityLevel.Error,
                    $"Soft delete column '{column.ColumnName}' is '{column.DataType}' and cannot hold a boolean flag.")
        };

        return new FieldCompatibility {
            SalesforceFieldName = "SoftDelete",
            TargetColumnName = column.ColumnName,
            FieldType = SalesforceFieldType.Boolean,
            Level = level,
            Message = message
        };
    }

    /// <summary>
    /// Checks the other direction, for Writeback: whether a Target Column's values can be written into a
    /// Salesforce field without loss, judged against the field's real describe rather than Salesforce defaults.
    /// </summary>
    /// <remarks>
    /// An Error here does not block the Binding: it forces the field to Inbound only, and the editor reports it
    /// as a warning. It is reserved for columns whose declared shape guarantees loss (more digits, more
    /// characters, a type Salesforce cannot take). A column that only might hold a bad value — unbounded text
    /// into a 255-character field — is a Warning: Salesforce refuses the bad value, and it becomes a Writeback
    /// Failure the user can see, rather than forcing every unbounded column to Inbound only.
    /// </remarks>
    public static FieldCompatibility CheckWriteback(string salesforceFieldName, SalesforceFieldType fieldType,
        SObjectField field, ColumnMetadata column, TargetDatabaseEngine engine) {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(column);

        var family = Classify(column.DataType, engine);
        var (level, message) = EvaluateWriteback(field, family, column);

        return new FieldCompatibility {
            SalesforceFieldName = salesforceFieldName,
            TargetColumnName = column.ColumnName,
            FieldType = fieldType,
            Level = level,
            Message = message
        };
    }

    private static (CompatibilityLevel, string) EvaluateWriteback(SObjectField field, ColumnFamily family,
        ColumnMetadata column) {
        var col = column.ColumnName;
        var type = column.DataType;
        var sf = $"{field.Name} ({field.Type})";

        if (family is ColumnFamily.Unknown) {
            return (CompatibilityLevel.Warning,
                $"Target type '{type}' on column '{col}' is not one this application recognises, so whether it fits {sf} cannot be checked.");
        }

        switch (field.Type.ToLowerInvariant()) {
            case "string" or "textarea" or "phone" or "email" or "url" or "picklist" or "multipicklist" or
                "combobox" or "encryptedstring" or "reference" or "id":
                if (field.RestrictedPicklist && !column.IsCheckConstrained) {
                    var values = string.Join(", ", field.PicklistValues.Where(v => v.Active).Select(v => v.Value).Take(10));
                    return (CompatibilityLevel.Warning,
                        $"{sf} accepts only its picklist values ({values}), and nothing limits column '{col}' to them; any other value is refused and recorded as a Writeback Failure.");
                }
                if (family is not ColumnFamily.Text) {
                    return (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') is sent to {sf} as text.");
                }
                if (field.Length > 0 && column.MaxLength is int length && length > field.Length) {
                    return (CompatibilityLevel.Error,
                        $"Column '{col}' holds up to {length} characters but {sf} holds {field.Length}, so longer values could never be written back.");
                }
                if (field.Length > 0 && column.MaxLength is null) {
                    return (CompatibilityLevel.Warning,
                        $"Column '{col}' ('{type}') has no length limit but {sf} holds {field.Length} characters; a longer value is refused and recorded as a Writeback Failure.");
                }
                return (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}.");

            case "double" or "currency" or "percent":
                return family switch {
                    ColumnFamily.Decimal when column.NumericScale is int scale && scale > field.Scale =>
                        (CompatibilityLevel.Error,
                            $"Column '{col}' keeps {scale} decimal places but {sf} keeps {field.Scale}, so values would be rounded."),
                    ColumnFamily.Decimal when column.NumericPrecision is int precision && column.NumericScale is int s &&
                                              field.Precision > 0 && precision - s > field.Precision - field.Scale =>
                        (CompatibilityLevel.Error,
                            $"Column '{col}' holds numbers with up to {precision - s} digits before the decimal point but {sf} holds {field.Precision - field.Scale}."),
                    ColumnFamily.Decimal or ColumnFamily.Integer =>
                        (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    _ => (CompatibilityLevel.Error, $"Column '{col}' ('{type}') is not numeric and cannot be written into {sf}.")
                };

            case "int" or "long":
                return family switch {
                    ColumnFamily.Integer => (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    ColumnFamily.Decimal when column.NumericScale is 0 =>
                        (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    ColumnFamily.Decimal => (CompatibilityLevel.Error,
                        $"Column '{col}' ('{type}') can hold fractions but {sf} holds whole numbers, so values would be cut."),
                    _ => (CompatibilityLevel.Error, $"Column '{col}' ('{type}') is not a whole number and cannot be written into {sf}.")
                };

            case "boolean":
                return family switch {
                    ColumnFamily.Boolean => (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    ColumnFamily.Integer => (CompatibilityLevel.Compatible,
                        $"Column '{col}' ('{type}') is sent to {sf} as false for 0 and true for anything else."),
                    _ => (CompatibilityLevel.Error, $"Column '{col}' ('{type}') cannot be written into the checkbox {sf}.")
                };

            case "date":
                return family switch {
                    ColumnFamily.Date => (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    ColumnFamily.Timestamp => (CompatibilityLevel.Error,
                        $"Column '{col}' ('{type}') carries a time that {sf} would drop."),
                    _ => (CompatibilityLevel.Error, $"Column '{col}' ('{type}') is not a date and cannot be written into {sf}.")
                };

            case "datetime":
                return family switch {
                    ColumnFamily.Timestamp => (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}."),
                    ColumnFamily.Date => (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') is sent to {sf} as midnight UTC."),
                    _ => (CompatibilityLevel.Error, $"Column '{col}' ('{type}') is not a date and time and cannot be written into {sf}.")
                };

            case "time":
                return family is ColumnFamily.Time
                    ? (CompatibilityLevel.Compatible, $"Column '{col}' ('{type}') fits {sf}.")
                    : (CompatibilityLevel.Error, $"Column '{col}' ('{type}') is not a time and cannot be written into {sf}.");

            case "address" or "location" or "base64" or "anytype" or "complexvalue":
                return (CompatibilityLevel.Error, $"{sf} cannot be written by Writeback.");

            default:
                return (CompatibilityLevel.Warning,
                    $"The Salesforce type of {sf} is not one this application recognises, so whether column '{col}' fits it cannot be checked.");
        }
    }

    private static (CompatibilityLevel, string) Evaluate(SalesforceFieldType fieldType, ColumnFamily family,
        ColumnMetadata column, TargetDatabaseEngine engine) {
        var col = column.ColumnName;
        var type = column.DataType;

        if (column.IsGenerated) {
            return (CompatibilityLevel.Error,
                $"Column '{col}' is generated by the database, which refuses any value written into it, so every write of {fieldType} would fail.");
        }

        if (fieldType.IsCompound()) {
            return (CompatibilityLevel.Error,
                $"{fieldType} is a compound field and arrives as a nested record. Map its flattened parts instead of the compound itself.");
        }

        if (fieldType is SalesforceFieldType.Unknown) {
            return (CompatibilityLevel.Warning,
                $"The Salesforce type of this field is not recognised, so its fit with '{type}' on column '{col}' cannot be checked.");
        }

        if (family is ColumnFamily.Unknown) {
            return (CompatibilityLevel.Warning,
                $"Target type '{type}' on column '{col}' is not one this application recognises, so the fit with {fieldType} cannot be checked.");
        }

        if (fieldType.IsTemporal()) {
            return EvaluateTemporal(fieldType, family, col, type, engine);
        }

        if (fieldType.IsNumeric()) {
            return EvaluateNumeric(fieldType, family, col, type);
        }

        if (fieldType.IsBoolean()) {
            return family switch {
                ColumnFamily.Boolean => (CompatibilityLevel.Compatible, $"{fieldType} fits '{type}'."),
                ColumnFamily.Integer => (CompatibilityLevel.Warning,
                    $"{fieldType} into '{type}' on column '{col}' will be stored as 0 and 1."),
                ColumnFamily.Text => (CompatibilityLevel.Warning,
                    $"{fieldType} into text column '{col}' ('{type}') will be stored as the words true and false."),
                _ => (CompatibilityLevel.Error, $"{fieldType} cannot be written into '{type}' on column '{col}'.")
            };
        }

        // Everything else is text-shaped.
        return family switch {
            ColumnFamily.Text => EvaluateTextLength(fieldType, column),
            _ => (CompatibilityLevel.Error,
                $"{fieldType} is text and cannot be written into '{type}' on column '{col}'.")
        };
    }

    private static (CompatibilityLevel, string) EvaluateTemporal(SalesforceFieldType fieldType,
        ColumnFamily family, string col, string type, TargetDatabaseEngine engine) {
        // SQLite has no temporal type; an epoch in an INTEGER column is the idiom there, so blocking it would
        // make the dialect unusable.
        if (engine is TargetDatabaseEngine.Sqlite && family is ColumnFamily.Integer) {
            return (CompatibilityLevel.Warning,
                $"{fieldType} into '{type}' on column '{col}' will be stored as a number, which is how SQLite holds dates.");
        }

        return (fieldType, family) switch {
            (SalesforceFieldType.DateTime, ColumnFamily.Timestamp) => Ok(fieldType, type),
            (SalesforceFieldType.DateTime, ColumnFamily.Date) => (CompatibilityLevel.Warning,
                $"{fieldType} into date column '{col}' ('{type}') will drop the time component."),

            (SalesforceFieldType.DateOnly, ColumnFamily.Date) => Ok(fieldType, type),
            (SalesforceFieldType.DateOnly, ColumnFamily.Timestamp) => Ok(fieldType, type),

            (SalesforceFieldType.TimeOnly, ColumnFamily.Time) => Ok(fieldType, type),

            (_, ColumnFamily.Text) => (CompatibilityLevel.Compatible,
                $"{fieldType} into text column '{col}' ('{type}') will be stored in its string form."),

            _ => (CompatibilityLevel.Error,
                $"{fieldType} cannot be written into '{type}' on column '{col}'. It needs a matching temporal or text column.")
        };
    }

    private static (CompatibilityLevel, string) EvaluateNumeric(SalesforceFieldType fieldType,
        ColumnFamily family, string col, string type) {
        var hasFraction = fieldType is not SalesforceFieldType.Integer;

        return family switch {
            ColumnFamily.Decimal => Ok(fieldType, type),
            ColumnFamily.Integer when !hasFraction => Ok(fieldType, type),
            ColumnFamily.Integer => (CompatibilityLevel.Warning,
                $"{fieldType} into integer column '{col}' ('{type}') will drop everything after the decimal point."),
            ColumnFamily.Text => (CompatibilityLevel.Warning,
                $"{fieldType} into text column '{col}' ('{type}') stores the number as text, which prevents arithmetic and ordering."),
            _ => (CompatibilityLevel.Error,
                $"{fieldType} is numeric and cannot be written into '{type}' on column '{col}'.")
        };
    }

    private static (CompatibilityLevel, string) EvaluateTextLength(SalesforceFieldType fieldType, ColumnMetadata column) {
        if (column.MaxLength is not int maxLength) {
            return Ok(fieldType, column.DataType);
        }

        if (!StandardMaxLengths.TryGetValue(fieldType, out var salesforceMax) || maxLength >= salesforceMax) {
            return Ok(fieldType, column.DataType);
        }

        return (CompatibilityLevel.Warning,
            $"{fieldType} can be up to {salesforceMax} characters but column '{column.ColumnName}' holds {maxLength}, so values may be truncated.");
    }

    private static (CompatibilityLevel, string) Ok(SalesforceFieldType fieldType, string dataType) =>
        (CompatibilityLevel.Compatible, $"{fieldType} fits '{dataType}'.");

    /// <summary>
    /// Maps a dialect's type name onto a shape. The families overlap heavily across dialects, so one shared
    /// table does most of the work and each dialect only overrides where it genuinely differs.
    /// </summary>
    private static ColumnFamily Classify(string dataType, TargetDatabaseEngine engine) {
        var name = dataType.Trim().ToLowerInvariant();

        // Strip any declared size — SQLite and some drivers report "varchar(50)" rather than "varchar".
        var parenIndex = name.IndexOf('(');
        if (parenIndex > 0) {
            name = name[..parenIndex].Trim();
        }

        // SQL Server's bit is the only dialect-specific boolean; every other name below is shared.
        if (engine is TargetDatabaseEngine.SqlServer && name is "bit") {
            return ColumnFamily.Boolean;
        }

        return name switch {
            "character varying" or "varchar" or "character" or "char" or "text" or "nvarchar" or "nchar" or
                "ntext" or "longtext" or "mediumtext" or "tinytext" or "citext" or "clob" => ColumnFamily.Text,

            "integer" or "int" or "int4" or "int8" or "int2" or "bigint" or "smallint" or "mediumint" or
                "tinyint" or "serial" or "bigserial" => ColumnFamily.Integer,

            "numeric" or "decimal" or "double precision" or "double" or "real" or "float" or "money" or
                "smallmoney" or "float8" or "float4" => ColumnFamily.Decimal,

            "boolean" or "bool" => ColumnFamily.Boolean,

            "date" => ColumnFamily.Date,

            "time" or "time without time zone" or "time with time zone" or "timetz" => ColumnFamily.Time,

            "timestamp" or "timestamp without time zone" or "timestamp with time zone" or "timestamptz" or
                "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => ColumnFamily.Timestamp,

            _ => ColumnFamily.Unknown
        };
    }
}
