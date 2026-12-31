namespace Database.Writeback;

/// <summary>How SQL Server's own capturing of changes is going.</summary>
public sealed record SqlServerCaptureHealth {
    /// <summary>How long since the capture job last looked at the log; null when that cannot be told.</summary>
    public TimeSpan? Quiet { get; init; }

    /// <summary>The newest error since the last scan that went well; null when there is none.</summary>
    public string? Error { get; init; }
}
