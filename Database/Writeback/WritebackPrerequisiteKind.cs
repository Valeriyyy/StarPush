namespace Database.Writeback;

/// <summary>What an unmet <see cref="WritebackPrerequisite"/> stops.</summary>
public enum WritebackPrerequisiteKind {
    /// <summary>Writeback cannot run without it: refuses a save, and demotes a Binding that is already Two-way.</summary>
    Required,

    /// <summary>
    /// Refuses a save, but never demotes a Binding: something that comes and goes, such as a stopped capture job.
    /// While Writeback runs, its health reports it instead.
    /// </summary>
    RequiredToSave,

    /// <summary>Stops nothing: something the user should know before choosing Two-way.</summary>
    Notice,

    /// <summary>Stops nothing: something the user should know before changing which fields are written back.</summary>
    MappingNotice
}
