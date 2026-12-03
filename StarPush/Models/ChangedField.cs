namespace StarPush.Models;

/// <summary>
/// A mapped Target Column and the converted value to write to it.
/// </summary>
public record ChangedField {
    public string FieldName { get; set; }
    public object? Value { get; set; }

    public ChangedField(string fieldName, object? value) {
        FieldName = fieldName;
        Value = value;
    }
}