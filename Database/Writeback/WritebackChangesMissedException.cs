namespace Database.Writeback;

/// <summary>
/// The change stream had to replace how the database keeps a table's changes, with no way to overlap the old and the
/// new, so changes made in that moment may never be written back.
/// </summary>
/// <remarks>
/// Thrown by a change stream after the replacement is done. Unlike <see cref="WritebackPositionLostException"/> the
/// position is still good: the Writeback worker records an Incident and carries on.
/// </remarks>
public sealed class WritebackChangesMissedException : Exception {
    public WritebackChangesMissedException(string message) : base(message) { }
}
