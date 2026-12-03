using Database.Models;

namespace Application.Connections;

/// <summary>
/// What has been loaded, held as one reference so a reader never sees half of it.
/// </summary>
/// <remarks>
/// A "loaded" flag beside a separate connection field would be two writes with no ordering between them,
/// and a reader outside the lock could see the flag set before the connection was visible — reporting no
/// Org Connection for one that exists, on exactly the code path that decides whether the worker runs. One
/// reference, written and read with <see cref="Volatile"/>, has no half-state to observe.
/// </remarks>
internal sealed record LoadedOrgConnection(OrgConnection? Connection);
