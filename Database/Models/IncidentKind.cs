namespace Database.Models;

public enum IncidentKind {
    /// <summary>One unbroken stretch of Retrying; each retry inside it counts an occurrence.</summary>
    Retrying,

    /// <summary>Syncing was running and stopped because something the user must fix went wrong.</summary>
    Blocked,

    /// <summary>Salesforce rejected the Checkpoint, so the changes between it and the oldest kept event are lost.</summary>
    CheckpointDiscarded,

    /// <summary>
    /// The Target Database discarded changes Writeback had not read, so the Writeback Position was lost and
    /// Writeback started again from then; the changes in between were never written back.
    /// </summary>
    WritebackPositionLost,

    /// <summary>
    /// Writeback had to replace how the Target Database keeps a table's changes without an overlap, so changes made
    /// in that moment may not have been written back.
    /// </summary>
    WritebackChangesMissed,

    /// <summary>The application started.</summary>
    Started,

    /// <summary>The application stopped cleanly.</summary>
    Stopped
}
