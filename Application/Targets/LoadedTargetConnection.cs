using Application.Connections;
using Database.Models;
using Database.Repositories.Interfaces;

namespace Application.Targets;

/// <summary>
/// What has been loaded, held as one reference so a reader never sees half of it.
/// </summary>
/// <remarks>
/// Same reasoning as <see cref="OrgConnectionProvider"/>: a "loaded" flag beside separate fields is two
/// writes with no ordering between them. The repository is built lazily and held here too, so the
/// decrypted password exists only for the duration of one <c>BuildConnectionString</c> call.
/// </remarks>
internal sealed class LoadedTargetConnection {
    public required TargetConnection? Connection { get; init; }
    public IRepository? Repository { get; set; }
}
