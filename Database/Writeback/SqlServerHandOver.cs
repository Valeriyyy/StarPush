namespace Database.Writeback;

/// <summary>What a SQL Server change stream does next about Captures being replaced.</summary>
internal enum SqlServerHandOver {
    /// <summary>Carry on reading.</summary>
    None,

    /// <summary>There is room for a Capture a table needs, so Writeback has to be armed again to make it.</summary>
    ArmAgain,

    /// <summary>
    /// A Capture is about to be replaced without an overlap: write a fence, and come back once it has been read.
    /// </summary>
    NeedsFence
}
