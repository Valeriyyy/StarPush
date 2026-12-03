using DTO;

namespace StarPush.ViewModels;

/// <summary>
/// Names a Target Column by the Salesforce field mapped to it, the way Salesforce shows that field: a compound's
/// part as "LastName (part of Name)" rather than the flattened "NameLastName" it is stored under.
/// </summary>
internal sealed class InboundFailureFieldNames(IReadOnlyList<TargetColumnDTO>? columns, IReadOnlyList<BindableFieldDTO>? fields) {
    public string Describe(string column) => Field(column) is { } field ? $"{field}, stored in {column}" : $"column {column}";

    private string? Field(string column) {
        if (fields?.FirstOrDefault(f => f.MappedColumnName == column) is { } field) {
            return Readable(field.Name, field.ParentName);
        }
        return columns?.FirstOrDefault(c => c.ColumnName == column)?.MappedSalesforceFieldName is { } mapped
            ? Readable(mapped, fields?.FirstOrDefault(f => f.Name == mapped)?.ParentName)
            : null;
    }

    private static string Readable(string name, string? parent) =>
        parent is not null && name.StartsWith(parent, StringComparison.Ordinal) && name.Length > parent.Length
            ? $"{name[parent.Length..]} (part of {parent})"
            : name;
}
