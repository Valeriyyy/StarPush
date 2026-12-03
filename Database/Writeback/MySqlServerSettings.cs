namespace Database.Writeback;

/// <summary>The server settings Writeback depends on, as the server reports them.</summary>
public sealed record MySqlServerSettings {
    public string LogBin { get; init; } = "";
    public string GtidMode { get; init; } = "";
    public string EnforceGtidConsistency { get; init; } = "";
    public string BinlogFormat { get; init; } = "";
    public string BinlogRowImage { get; init; } = "";
    public string BinlogRowMetadata { get; init; } = "";
    public string UserName { get; init; } = "";
}
