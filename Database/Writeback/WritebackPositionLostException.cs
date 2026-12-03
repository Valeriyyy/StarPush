namespace Database.Writeback;

/// <summary>
/// The Target Database discarded changes Writeback had not read yet (a purged MySQL binary log, an invalidated
/// Postgres slot), so the Writeback Position can no longer be resumed from.
/// </summary>
/// <remarks>
/// Thrown by a change stream. The Writeback worker records an Incident and starts again from now; the changes in
/// the gap are never written back.
/// </remarks>
public sealed class WritebackPositionLostException : Exception {
    public WritebackPositionLostException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}
