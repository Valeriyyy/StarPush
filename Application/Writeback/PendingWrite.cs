namespace Application.Writeback;

internal sealed class PendingWrite {
    public required WritebackBindingPlan Binding { get; init; }
    public required PendingWriteOperation Operation { get; init; }
    public required string RowKey { get; init; }
    public string? SalesforceId { get; init; }
    public object? KeyValue { get; init; }
    public string? KeyText { get; init; }
    public required Dictionary<string, object?> Fields { get; init; }
}
