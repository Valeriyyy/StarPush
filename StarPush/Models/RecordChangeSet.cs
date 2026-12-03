namespace StarPush.Models;

public record RecordChangeSet {
    public List<ChangedField> ChangedFields { get; } = new();

    public Dictionary<string, object> ToDataObject() {
        var data = new Dictionary<string, object>();
        foreach (var field in ChangedFields) {
            data[field.FieldName] = field.Value!;
        }
        return data;
    }
}
