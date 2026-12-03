using Database.Models;

namespace Application.Runtime;

internal sealed class IncidentTrack {
    public RunState? Last;

    /// <summary>Whether this direction has been Running since the application started.</summary>
    public bool HasRun;
    public (int Id, IncidentKind Kind)? Open;
    public (int Id, DateTimeOffset EndedAt)? Recovered;
}
