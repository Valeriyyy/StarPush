namespace Salesforce.Avro;

public static class SalesforceFieldTypeExtensions {
    /// <summary>True for the types that share the Avro <c>long</c> and differ only by doc annotation.</summary>
    public static bool IsTemporal(this SalesforceFieldType type) => type is
        SalesforceFieldType.DateTime or SalesforceFieldType.DateOnly or SalesforceFieldType.TimeOnly;

    public static bool IsNumeric(this SalesforceFieldType type) => type is
        SalesforceFieldType.Integer or SalesforceFieldType.Double or
        SalesforceFieldType.Currency or SalesforceFieldType.Percent;

    public static bool IsBoolean(this SalesforceFieldType type) => type is SalesforceFieldType.Boolean;

    /// <summary>
    /// True for the types that arrive as a nested Avro record. A compound field has no single value to write,
    /// so mapping one as a whole is always an error — its flattened parts are what can be mapped.
    /// </summary>
    public static bool IsCompound(this SalesforceFieldType type) => type is
        SalesforceFieldType.Address or SalesforceFieldType.Location or
        SalesforceFieldType.PersonName or SalesforceFieldType.ComplexValueType;
}
