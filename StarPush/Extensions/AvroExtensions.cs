using Avro.Generic;

namespace StarPush.Extensions;
public static class AvroExtensions {
    public static bool GetTypedValue<T>(this GenericRecord gr, string fieldName, out T value) {
        if (gr.TryGetValue(fieldName, out object? fieldValue) && fieldValue is T t) {
            value = t;
            return true;
        }
        value = default;
        return false;
    }
}
